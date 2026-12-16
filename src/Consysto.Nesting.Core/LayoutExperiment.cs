namespace Consysto.Nesting.Core;

public sealed record ExperimentPlacementUpdate(
    Guid PlacementId,double X,double Y,double Angle=0,
    bool Mirrored=false,int? SheetIndex=null);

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
    public bool IsFrozen { get; private set; }
    public string Revision => LayoutSession.ComputeRevision(Parts,Layout);

    internal void Freeze()=>IsFrozen=true;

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
            var target=new NestingSheet
            {
                Index=sheet.Index,
                Material=sheet.Material,
                ThicknessMm=sheet.ThicknessMm
            };
            target.Placements.AddRange(sheet.Placements);
            target.Graphics.AddRange(sheet.Graphics);
            copy.Sheets.Add(target);
        }
        return new LayoutExperiment(Guid.NewGuid(),session.Parts.ToArray(),copy,
            session.RevisionId);
    }

    public LayoutCommandResult Move(IReadOnlyCollection<Guid> ids,double dx,double dy)
    {
        if(IsFrozen)return LayoutCommandResult.Fail("Эксперимент заморожен после отправки предложения оператору.");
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
        if(IsFrozen)return LayoutCommandResult.Fail("Эксперимент заморожен после отправки предложения оператору.");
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
        if(IsFrozen)return LayoutCommandResult.Fail("Эксперимент заморожен после отправки предложения оператору.");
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

    /// <summary>Absolute placement of one instance, optionally moving it to another
    /// sheet. Missing sheets up to sheetIndex are created automatically.</summary>
    public LayoutCommandResult SetPlacement(Guid id,double x,double y,double angle,
        bool mirrored,int? sheetIndex=null)
    {
        if(IsFrozen)return LayoutCommandResult.Fail("Эксперимент заморожен после отправки предложения оператору.");
        var outcome=ApplyPlacementUpdate(id,x,y,angle,mirrored,sheetIndex);
        if(outcome.Ok)Touch();
        return outcome;
    }

    /// <summary>Atomically applies multiple placement updates (including sheet transfers).
    /// Any error rolls back the entire batch.</summary>
    public LayoutCommandResult BatchSetPlacements(
        IReadOnlyList<ExperimentPlacementUpdate> updates)
    {
        if(IsFrozen)return LayoutCommandResult.Fail("Эксперимент заморожен после отправки предложения оператору.");
        if(updates==null||updates.Count==0)
            return LayoutCommandResult.Fail("Список размещений пуст.");
        var snapshot=SnapshotSheets();
        foreach(var u in updates)
        {
            var outcome=ApplyPlacementUpdate(u.PlacementId,u.X,u.Y,u.Angle,
                u.Mirrored,u.SheetIndex);
            if(!outcome.Ok)
            {
                RestoreSheets(snapshot);
                return outcome;
            }
        }
        Touch();
        return LayoutCommandResult.Success;
    }

    public int AddSheet(string? material=null,double? thicknessMm=null)
    {
        if(IsFrozen)throw new InvalidOperationException("Эксперимент заморожен после отправки предложения оператору.");
        int nextIndex=Layout.Sheets.Count;
        var template=Layout.Sheets.FirstOrDefault();
        var fallbackPart=Parts.FirstOrDefault();
        var sheet=new NestingSheet
        {
            Index=nextIndex,
            Material=material??template?.Material??fallbackPart?.Material??"",
            ThicknessMm=thicknessMm??template?.ThicknessMm??fallbackPart?.ThicknessMm??0
        };
        Layout.Sheets.Add(sheet);
        Touch();
        return nextIndex;
    }

    public int RemoveEmptySheets()
    {
        if(IsFrozen)throw new InvalidOperationException("Эксперимент заморожен после отправки предложения оператору.");
        if(Layout.Sheets.Count<=1)return 0;
        var kept=Layout.Sheets
            .Where(s=>s.Placements.Count>0||s.Graphics.Count>0)
            .ToList();
        if(kept.Count==0)kept.Add(Layout.Sheets[0]);
        int removed=Layout.Sheets.Count-kept.Count;
        if(removed<=0)return 0;
        Layout.Sheets.Clear();
        for(int i=0;i<kept.Count;i++)
        {
            var src=kept[i];
            var reindexed=new NestingSheet
            {
                Index=i,
                Material=src.Material,
                ThicknessMm=src.ThicknessMm
            };
            reindexed.Graphics.AddRange(src.Graphics);
            foreach(var p in src.Placements)
                reindexed.Placements.Add(p with{SheetIndex=i});
            Layout.Sheets.Add(reindexed);
        }
        Touch();
        return removed;
    }

    private LayoutCommandResult ApplyPlacementUpdate(Guid id,double x,double y,double angle,
        bool mirrored,int? sheetIndex)
    {
        if(!double.IsFinite(x)||!double.IsFinite(y)||!double.IsFinite(angle))
            return LayoutCommandResult.Fail("Недопустимые координаты или угол.");
        if(sheetIndex.HasValue&&(sheetIndex.Value<0||sheetIndex.Value>=500))
            return LayoutCommandResult.Fail("Недопустимый номер листа.");
        if(!TryFind(id,out int currentSheetIndex,out int sheetListIndex,out int index))
            return LayoutCommandResult.Fail("Размещение не найдено.");
        var sourceList=Layout.Sheets[sheetListIndex];
        var current=sourceList.Placements[index];
        if(mirrored&&!current.Part.AllowAutoMirror)
            return LayoutCommandResult.Fail(
                $"Для детали «{current.Part.Name}» зеркалирование не разрешено.");
        int targetSheetIndex=sheetIndex??currentSheetIndex;
        var updated=current with
        {
            OriginX=x,
            OriginY=y,
            RotationDegrees=PlacementGeometry.Normalize(angle),
            Mirrored=mirrored,
            SheetIndex=targetSheetIndex
        };
        if(targetSheetIndex==currentSheetIndex)
        {
            sourceList.Placements[index]=updated;
            return LayoutCommandResult.Success;
        }
        var targetSheet=EnsureSheet(targetSheetIndex,current.Part);
        sourceList.Placements.RemoveAt(index);
        targetSheet.Placements.Add(updated);
        return LayoutCommandResult.Success;
    }

    private NestingSheet EnsureSheet(int sheetIndex,PartDefinition fallbackPart)
    {
        var existing=Layout.Sheets.FirstOrDefault(s=>s.Index==sheetIndex);
        if(existing!=null)return existing;
        var template=Layout.Sheets.FirstOrDefault();
        string mat=template?.Material??fallbackPart.Material;
        double thick=template?.ThicknessMm??fallbackPart.ThicknessMm;
        for(int i=Layout.Sheets.Count;i<=sheetIndex;i++)
        {
            var created=new NestingSheet
            {
                Index=i,
                Material=mat,
                ThicknessMm=thick
            };
            Layout.Sheets.Add(created);
        }
        return Layout.Sheets.First(s=>s.Index==sheetIndex);
    }

    private List<NestingSheet> SnapshotSheets()
    {
        var copy=new List<NestingSheet>(Layout.Sheets.Count);
        foreach(var s in Layout.Sheets)
        {
            var sheet=new NestingSheet
            {
                Index=s.Index,
                Material=s.Material,
                ThicknessMm=s.ThicknessMm
            };
            sheet.Placements.AddRange(s.Placements);
            sheet.Graphics.AddRange(s.Graphics);
            copy.Add(sheet);
        }
        return copy;
    }

    private void RestoreSheets(List<NestingSheet> snapshot)
    {
        Layout.Sheets.Clear();
        Layout.Sheets.AddRange(snapshot);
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
