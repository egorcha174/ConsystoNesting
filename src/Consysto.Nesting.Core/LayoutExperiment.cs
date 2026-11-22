namespace Consysto.Nesting.Core;

/// <summary>A private working copy of the current layout. An external agent can
/// try moves, rotations and mirrors here without touching the operator's
/// layout. Nothing is applied until the operator confirms the proposal in the
/// application window.</summary>
public sealed class LayoutExperiment
{
    private LayoutExperiment(Guid id,IReadOnlyList<PartDefinition> parts,
        NestingResult layout,string baseRevision)
    {
        Id=id;Parts=parts;Layout=layout;BaseRevision=baseRevision;
        CreatedUtc=DateTimeOffset.UtcNow;TouchedUtc=CreatedUtc;
    }

    public Guid Id { get; }
    public IReadOnlyList<PartDefinition> Parts { get; }
    public NestingResult Layout { get; }
    /// <summary>Revision of the live layout when the copy was taken.</summary>
    public string BaseRevision { get; }
    public DateTimeOffset CreatedUtc { get; }
    public DateTimeOffset TouchedUtc { get; private set; }
    public string Revision => LayoutSession.ComputeRevision(Parts,Layout);

    public static LayoutExperiment Create(LayoutSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if(session.Layout==null)
            throw new InvalidOperationException(
                "Раскладка не создана — эксперимент невозможен.");
        var source=session.Layout;
        var copy=new NestingResult{Options=source.Options};
        foreach(var sheet in source.Sheets.OrderBy(s=>s.Index))
        {
            var target=new NestingSheet{Index=sheet.Index};
            target.Placements.AddRange(sheet.Placements);
            copy.Sheets.Add(target);
        }
        return new LayoutExperiment(Guid.NewGuid(),session.Parts.ToArray(),copy,
            session.RevisionId);
    }

    public LayoutCommandResult Move(IReadOnlyCollection<Guid> ids,double dx,double dy)
    {
        if(!double.IsFinite(dx)||!double.IsFinite(dy))
            return LayoutCommandResult.Fail("Недопустимый сдвиг.");
        if(!Group(ids,out var groups,out var error))return error!;
        foreach(var group in groups!)
        {
            if(!LayoutGroupCommands.Translate(Layout,group.Sheet,group.Indices,dx,dy,
                out string reason,out _,true))
                return LayoutCommandResult.Fail(reason);
        }
        Touch();
        return LayoutCommandResult.Success;
    }

    public LayoutCommandResult Rotate(IReadOnlyCollection<Guid> ids,double degrees,
        bool individually=false)
    {
        if(!double.IsFinite(degrees))
            return LayoutCommandResult.Fail("Недопустимый угол.");
        if(!Group(ids,out var groups,out var error))return error!;
        foreach(var group in groups!)
        {
            if(!LayoutGroupCommands.Rotate(Layout,group.Sheet,group.Indices,degrees,
                !individually&&group.Indices.Count>1,out string reason,out _,true))
                return LayoutCommandResult.Fail(reason);
        }
        Touch();
        return LayoutCommandResult.Success;
    }

    public LayoutCommandResult Mirror(IReadOnlyCollection<Guid> ids)
    {
        if(ids.Count==0)return LayoutCommandResult.Fail("Не указаны размещения.");
        foreach(var id in ids)
        {
            if(!TryFind(id,out _,out int sheet,out int index))continue;
            if(Layout.Sheets[sheet].Placements[index].Part.AllowAutoMirror)continue;
            return LayoutCommandResult.Fail(
                $"Для детали «{Layout.Sheets[sheet].Placements[index].Part.Name}» "+
                "зеркалирование не разрешено.");
        }
        if(!Group(ids,out var groups,out var error))return error!;
        foreach(var group in groups!)
        {
            if(!LayoutGroupCommands.Mirror(Layout,group.Sheet,group.Indices,
                group.Indices.Count>1,out string reason,out _,true))
                return LayoutCommandResult.Fail(reason);
        }
        Touch();
        return LayoutCommandResult.Success;
    }

    /// <summary>Absolute placement of one instance. This is the main command an
    /// external agent needs: coordinates, angle and mirror flag in one step.</summary>
    public LayoutCommandResult SetPlacement(Guid id,double x,double y,double angle,
        bool mirrored)
    {
        if(!double.IsFinite(x)||!double.IsFinite(y)||!double.IsFinite(angle))
            return LayoutCommandResult.Fail("Недопустимые координаты или угол.");
        if(!TryFind(id,out int sheetIndex,out int sheet,out int index))
            return LayoutCommandResult.Fail("Размещение не найдено.");
        var list=Layout.Sheets[sheet];
        var current=list.Placements[index];
        if(mirrored&&!current.Part.AllowAutoMirror)
            return LayoutCommandResult.Fail(
                $"Для детали «{current.Part.Name}» зеркалирование не разрешено.");
        list.Placements[index]=current with{OriginX=x,OriginY=y,
            RotationDegrees=PlacementGeometry.Normalize(angle),Mirrored=mirrored,
            SheetIndex=sheetIndex};
        Touch();
        return LayoutCommandResult.Success;
    }

    public bool TryFind(Guid id,out int sheetIndex,out int sheetListIndex,out int index)
    {
        for(int s=0;s<Layout.Sheets.Count;s++)
        {
            var sheet=Layout.Sheets[s];
            for(int i=0;i<sheet.Placements.Count;i++)
                if(sheet.Placements[i].Id==id)
                {
                    sheetIndex=sheet.Index;sheetListIndex=s;index=i;
                    return true;
                }
        }
        sheetIndex=-1;sheetListIndex=-1;index=-1;
        return false;
    }

    private bool Group(IReadOnlyCollection<Guid> ids,out List<SheetGroup>? groups,
        out LayoutCommandResult? error)
    {
        groups=null;error=null;
        if(ids.Count==0)
        {
            error=LayoutCommandResult.Fail("Не указаны размещения.");
            return false;
        }
        var bySheet=new Dictionary<int,SheetGroup>();
        foreach(var id in ids)
        {
            if(!TryFind(id,out int sheetIndex,out int sheet,out int index))
            {
                error=LayoutCommandResult.Fail(
                    "Размещение "+id.ToString("N")+" не найдено.");
                return false;
            }
            if(!bySheet.TryGetValue(sheet,out var group))
                bySheet[sheet]=group=new SheetGroup(sheetIndex);
            group.Indices.Add(index);
        }
        groups=bySheet.Values.ToList();
        return true;
    }

    private void Touch()=>TouchedUtc=DateTimeOffset.UtcNow;

    private sealed class SheetGroup(int sheet)
    {
        public int Sheet { get; }=sheet;
        public List<int> Indices { get; }=new();
    }
}
