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
        out IReadOnlyList<PlacementSnapshot> previous)
    {
        previous=Array.Empty<PlacementSnapshot>();reason="";
        var snap=Snapshot(result,sheetIndex,indices);
        if(snap.Count==0){reason="Нет выделенных деталей.";return false;}
        var placements=result.Sheets.Single(x=>x.Index==sheetIndex).Placements;
        try
        {
            foreach(var entry in snap)placements[entry.Index]=transform(entry.Index,entry.Before);
            if(!LayoutSafety.Validate(result,sheetIndex,out reason))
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
        double deltaX,double deltaY,out string reason,out IReadOnlyList<PlacementSnapshot> previous)
    {
        if(!double.IsFinite(deltaX)||!double.IsFinite(deltaY))throw new ArgumentOutOfRangeException(nameof(deltaX));
        return TryTransform(result,sheetIndex,indices,(_,p)=>p with
        {OriginX=p.OriginX+deltaX,OriginY=p.OriginY+deltaY},out reason,out previous);
    }

    public static bool Rotate(NestingResult result,int sheetIndex,IEnumerable<int> indices,double angle,
        bool aroundCommonCenter,out string reason,out IReadOnlyList<PlacementSnapshot> previous)
    {
        if(!double.IsFinite(angle))throw new ArgumentOutOfRangeException(nameof(angle));
        var snap=Snapshot(result,sheetIndex,indices);
        if(snap.Count==0){reason="Нет выделенных деталей.";previous=Array.Empty<PlacementSnapshot>();return false;}
        double cx=0,cy=0;
        if(aroundCommonCenter)
        {
            var bounds=snap.Select(x=>PlacementGeometry.PlacedCutBounds(x.Before)).ToArray();
            cx=(bounds.Min(b=>b.MinX)+bounds.Max(b=>b.MaxX))/2;
            cy=(bounds.Min(b=>b.MinY)+bounds.Max(b=>b.MaxY))/2;
        }
        return TryTransform(result,sheetIndex,snap.Select(x=>x.Index),(_,p)=>
        {
            if(!aroundCommonCenter)return PlacementGeometry.RotateAroundCenter(p,angle);
            var oldBounds=PlacementGeometry.RotatedCutBounds(p.Part,p.RotationDegrees);
            var nextAngle=PlacementGeometry.Normalize(p.RotationDegrees+angle);
            var nextBounds=PlacementGeometry.RotatedCutBounds(p.Part,nextAngle);
            double rad=angle*Math.PI/180,cos=Math.Cos(rad),sin=Math.Sin(rad);
            double tx=p.OriginX-oldBounds.MinX-cx,ty=p.OriginY-oldBounds.MinY-cy;
            double nx=cx+tx*cos-ty*sin,ny=cy+tx*sin+ty*cos;
            return p with {OriginX=nx+nextBounds.MinX,OriginY=ny+nextBounds.MinY,RotationDegrees=nextAngle};
        },out reason,out previous);
    }
    public static bool Align(NestingResult result,int sheetIndex,IEnumerable<int> indices,int anchorIndex,
        LayoutAlignment alignment,out string reason,out IReadOnlyList<PlacementSnapshot> previous)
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
        },out reason,out previous);
    }

    public static bool Distribute(NestingResult result,int sheetIndex,IEnumerable<int> indices,
        LayoutDistribution axis,out string reason,out IReadOnlyList<PlacementSnapshot> previous)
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
        },out reason,out previous);
    }
}


