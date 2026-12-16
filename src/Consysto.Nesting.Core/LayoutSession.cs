using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Consysto.Nesting.Core;

public sealed record LayoutCommandResult(bool Ok,string Reason)
{
    public static LayoutCommandResult Success { get; } = new(true,"");
    public static LayoutCommandResult Fail(string reason)=>new(false,reason);
}

/// <summary>One completed, meaningful layout operation. Mouse movement is not
/// recorded; only finished actions with their before/after metrics are.</summary>
public sealed record LayoutOperationRecord(
    int Sequence,DateTimeOffset AtUtc,string Kind,string Description,
    IReadOnlyList<Guid> PlacementIds,string RevisionBefore,string RevisionAfter,
    NestingQualityMetrics MetricsBefore,NestingQualityMetrics MetricsAfter,
    bool ValidAfter,bool Accepted,string? Note);

public readonly record struct LayoutStateStamp(string Revision,NestingQualityMetrics Metrics);

/// <summary>Single owner of the editable layout state. The desktop window, the
/// optimizer and the MCP bridge all go through these commands instead of
/// mutating placements on their own. Every successful command is journaled
/// with stable placement ids, revisions and quality metrics.</summary>
public sealed class LayoutSession
{
    public const int MaxJournalEntries=5000;
    private readonly List<LayoutOperationRecord> journal=new();
    private int sequence;

    public List<PartDefinition> Parts { get; }=new();
    public List<Dictionary<string,LayerOperation>> LayerMaps { get; }=new();
    public NestingResult? Layout { get; private set; }
    public IReadOnlyList<LayoutOperationRecord> Journal=>journal;

    public int ExpectedCount=>Parts.Sum(p=>p.Quantity);
    public int TotalCount=>Layout?.TotalCount??0;

    public LayoutStateStamp Stamp()=>new(RevisionId,CurrentMetrics());

    /// <summary>Deterministic fingerprint of the complete layout state. Used to
    /// reject applying an experiment to a layout the operator has changed.</summary>
    public string RevisionId=>ComputeRevision(Parts,Layout);

    private NestingQualityMetrics CurrentMetrics()=>Layout==null
        ?new NestingQualityMetrics(0,0,0,0,0):NestingQuality.Measure(Layout);

    public void AdoptLayout(NestingResult layout,string kind,string description,
        bool accepted=true,string? note=null,IReadOnlyCollection<Guid>? placementIds=null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var before=Stamp();
        Layout=layout;
        Record(kind,description,placementIds??Array.Empty<Guid>(),before,accepted,note);
    }

    public void AdoptPartsAndLayout(IReadOnlyList<PartDefinition> updatedParts,NestingResult layout,
        string kind,string description,bool accepted=true,string? note=null,
        IReadOnlyCollection<Guid>? placementIds=null)
    {
        ArgumentNullException.ThrowIfNull(updatedParts);
        ArgumentNullException.ThrowIfNull(layout);
        if(updatedParts.Count!=LayerMaps.Count)
            throw new ArgumentException("Количество деталей должно совпадать со списком карт слоёв.",nameof(updatedParts));
        var before=Stamp();
        Parts.Clear();Parts.AddRange(updatedParts);
        Layout=layout;
        Record(kind,description,placementIds??Array.Empty<Guid>(),before,accepted,note);
    }

    /// <summary>Drops the layout (import, quantity or sheet-parameter change).
    /// Source parts are kept.</summary>
    public void ClearLayout(string kind,string description)
    {
        var before=Stamp();
        Layout=null;
        Record(kind,description,Array.Empty<Guid>(),before,true,null);
    }

    public void LoadProject(IReadOnlyList<PartDefinition> parts,
        IReadOnlyList<Dictionary<string,LayerOperation>> layerMaps,
        NestingResult layout,string description)
    {
        var before=Stamp();
        Parts.Clear();Parts.AddRange(parts);
        LayerMaps.Clear();LayerMaps.AddRange(layerMaps);
        Layout=layout;
        Record("project-open",description,Array.Empty<Guid>(),before,true,null);
    }

    public void ClearAll(string description)
    {
        var before=Stamp();
        Parts.Clear();LayerMaps.Clear();Layout=null;
        Record("clear",description,Array.Empty<Guid>(),before,true,null);
    }

    /// <summary>Records an operation performed outside this class (drag preview,
    /// clipboard, undo) so the journal stays complete.</summary>
    public void RecordChange(string kind,string description,IEnumerable<Guid> placementIds,
        LayoutStateStamp before,bool accepted=true,string? note=null)
        =>Record(kind,description,placementIds,before,accepted,note);

    /// <summary>Records a search attempt that did not change the layout.</summary>
    public void RecordAttempt(string kind,string description,bool accepted,string? note=null)
        =>Record(kind,description,Array.Empty<Guid>(),Stamp(),accepted,note);

    /// <summary>Changes the operator's mirror permission for one part. The part
    /// record is replaced everywhere, placements keep their ids, the revision
    /// changes because part metadata is part of it.</summary>
    public int SetMirrorPermission(int partIndex,bool allowed)
    {
        if(partIndex<0||partIndex>=Parts.Count)
            throw new ArgumentOutOfRangeException(nameof(partIndex));
        var current=Parts[partIndex];
        if(current.AllowAutoMirror==allowed)return 0;
        var before=Stamp();
        var updated=current with{AllowAutoMirror=allowed};
        Parts[partIndex]=updated;
        int placements=ReplacePartReferences(current,updated);
        Record("mirror-permission",
            $"Зеркало для «{updated.Name}»: "+(allowed?"разрешено":"запрещено"),
            Array.Empty<Guid>(),before);
        return placements;
    }

    /// <summary>Bulk variant: one journal entry for every part that changes.</summary>
    public int SetMirrorPermissionAll(bool allowed)
    {
        var before=Stamp();
        int changedParts=0,placements=0;
        for(int i=0;i<Parts.Count;i++)
        {
            var current=Parts[i];
            if(current.AllowAutoMirror==allowed)continue;
            var updated=current with{AllowAutoMirror=allowed};
            Parts[i]=updated;
            changedParts++;
            placements+=ReplacePartReferences(current,updated);
        }
        if(changedParts>0)
            Record("mirror-permission",
                $"Зеркало {(allowed?"разрешено":"запрещено")} для всех деталей "+
                $"({changedParts} из {Parts.Count})",
                Array.Empty<Guid>(),before);
        return changedParts;
    }

    public (bool Changed, bool LayoutCleared) UpdatePart(int partIndex,int? quantity=null,
        string? material=null,double? thicknessMm=null,bool? allowAutoMirror=null,int? bendCount=null)
    {
        if(partIndex<0||partIndex>=Parts.Count)
            throw new ArgumentOutOfRangeException(nameof(partIndex),"Индекс детали вне диапазона.");
        if(quantity.HasValue&&(quantity.Value<1||quantity.Value>10000))
            throw new ArgumentOutOfRangeException(nameof(quantity),"Количество детали должно быть от 1 до 10000.");
        if(thicknessMm.HasValue&&(!double.IsFinite(thicknessMm.Value)||thicknessMm.Value<0))
            throw new ArgumentOutOfRangeException(nameof(thicknessMm),"Толщина должна быть неотрицательной.");
        if(bendCount.HasValue&&(bendCount.Value<0||bendCount.Value>1000))
            throw new ArgumentOutOfRangeException(nameof(bendCount),"Число гибов должно быть от 0 до 1000.");

        var current=Parts[partIndex];
        int nextQty=quantity??current.Quantity;
        string nextMat=material!=null
            ?(string.IsNullOrWhiteSpace(material)?"Не указан":material.Trim())
            :current.Material;
        double nextThick=thicknessMm.HasValue?Math.Round(thicknessMm.Value,3):current.ThicknessMm;
        bool nextMirror=allowAutoMirror??current.AllowAutoMirror;
        int nextBends=bendCount??current.BendCount;

        if(nextQty==current.Quantity&&
           string.Equals(nextMat,current.Material,StringComparison.Ordinal)&&
           Math.Abs(nextThick-current.ThicknessMm)<=1e-6&&
           nextMirror==current.AllowAutoMirror&&
           nextBends==current.BendCount)
            return (false,false);

        var before=Stamp();
        var updated=current with
        {
            Quantity=nextQty,
            Material=nextMat,
            ThicknessMm=nextThick,
            AllowAutoMirror=nextMirror,
            BendCount=nextBends
        };
        Parts[partIndex]=updated;
        bool layoutCleared=false;
        if(nextQty!=current.Quantity&&Layout!=null)
        {
            Layout=null;
            layoutCleared=true;
        }
        else
        {
            ReplacePartReferences(current,updated);
        }
        Record("part-update",$"Обновлена деталь «{updated.Name}»",Array.Empty<Guid>(),before);
        return (true,layoutCleared);
    }

    public (int ChangedParts, bool LayoutCleared) UpdateAllParts(int? quantity=null,
        string? material=null,double? thicknessMm=null,bool? allowAutoMirror=null,int? bendCount=null)
    {
        if(quantity.HasValue&&(quantity.Value<1||quantity.Value>10000))
            throw new ArgumentOutOfRangeException(nameof(quantity),"Количество детали должно быть от 1 до 10000.");
        if(thicknessMm.HasValue&&(!double.IsFinite(thicknessMm.Value)||thicknessMm.Value<0))
            throw new ArgumentOutOfRangeException(nameof(thicknessMm),"Толщина должна быть неотрицательной.");
        if(bendCount.HasValue&&(bendCount.Value<0||bendCount.Value>1000))
            throw new ArgumentOutOfRangeException(nameof(bendCount),"Число гибов должно быть от 0 до 1000.");

        var before=Stamp();
        int changed=0;
        bool qtyChanged=false;
        for(int i=0;i<Parts.Count;i++)
        {
            var current=Parts[i];
            int nextQty=quantity??current.Quantity;
            string nextMat=material!=null
                ?(string.IsNullOrWhiteSpace(material)?"Не указан":material.Trim())
                :current.Material;
            double nextThick=thicknessMm.HasValue?Math.Round(thicknessMm.Value,3):current.ThicknessMm;
            bool nextMirror=allowAutoMirror??current.AllowAutoMirror;
            int nextBends=bendCount??current.BendCount;

            if(nextQty==current.Quantity&&
               string.Equals(nextMat,current.Material,StringComparison.Ordinal)&&
               Math.Abs(nextThick-current.ThicknessMm)<=1e-6&&
               nextMirror==current.AllowAutoMirror&&
               nextBends==current.BendCount)
                continue;

            var updated=current with
            {
                Quantity=nextQty,
                Material=nextMat,
                ThicknessMm=nextThick,
                AllowAutoMirror=nextMirror,
                BendCount=nextBends
            };
            Parts[i]=updated;
            changed++;
            if(nextQty!=current.Quantity)qtyChanged=true;
            else if(Layout!=null)ReplacePartReferences(current,updated);
        }
        bool layoutCleared=false;
        if(qtyChanged&&Layout!=null)
        {
            Layout=null;
            layoutCleared=true;
        }
        if(changed>0)
            Record("part-update",$"Обновлены параметры деталей ({changed} из {Parts.Count})",
                Array.Empty<Guid>(),before);
        return (changed,layoutCleared);
    }

    public int RemoveParts(IReadOnlyCollection<int> partIndices)
    {
        if(partIndices==null||partIndices.Count==0)return 0;
        var distinct=partIndices.Distinct().OrderDescending().ToArray();
        foreach(int idx in distinct)
            if(idx<0||idx>=Parts.Count)
                throw new ArgumentOutOfRangeException(nameof(partIndices),$"Индекс детали {idx} вне диапазона.");

        var before=Stamp();
        foreach(int idx in distinct)
        {
            Parts.RemoveAt(idx);
            if(idx<LayerMaps.Count)LayerMaps.RemoveAt(idx);
        }
        if(Layout!=null)Layout=null;
        Record("parts-remove",$"Удалено деталей: {distinct.Length}",Array.Empty<Guid>(),before);
        return distinct.Length;
    }

    public (int Added, int Merged) AppendParts(IReadOnlyList<PartDefinition> newParts,
        IReadOnlyList<Dictionary<string,LayerOperation>> newMaps,bool mergeIdentical,string description)
    {
        ArgumentNullException.ThrowIfNull(newParts);
        ArgumentNullException.ThrowIfNull(newMaps);
        if(newParts.Count!=newMaps.Count)
            throw new ArgumentException("Число деталей и карт слоёв должно совпадать.");
        if(newParts.Count==0)return (0,0);

        var before=Stamp();
        int added=0,merged=0;
        for(int i=0;i<newParts.Count;i++)
        {
            var candidate=newParts[i];
            var map=newMaps[i];
            int matchIdx=mergeIdentical?FindSimilarPartIndex(candidate):-1;
            if(matchIdx>=0)
            {
                var existing=Parts[matchIdx];
                Parts[matchIdx]=existing with{Quantity=existing.Quantity+candidate.Quantity};
                merged++;
            }
            else
            {
                Parts.Add(candidate);
                LayerMaps.Add(map);
                added++;
            }
        }
        if(added>0||merged>0)
        {
            if(Layout!=null)Layout=null;
            Record("import",description,Array.Empty<Guid>(),before);
        }
        return (added,merged);
    }

    private int FindSimilarPartIndex(PartDefinition candidate)
    {
        for(int i=0;i<Parts.Count;i++)
        {
            var p=Parts[i];
            if(!string.Equals(p.Material,candidate.Material,StringComparison.OrdinalIgnoreCase))continue;
            if(Math.Abs(p.ThicknessMm-candidate.ThicknessMm)>0.01)continue;
            if(Math.Abs(p.Bounds.Width-candidate.Bounds.Width)>0.05)continue;
            if(Math.Abs(p.Bounds.Height-candidate.Bounds.Height)>0.05)continue;
            if(p.Geometry.Elements.Count!=candidate.Geometry.Elements.Count)continue;
            if(string.Equals(p.Name,candidate.Name,StringComparison.OrdinalIgnoreCase)||
               string.Equals(p.SourcePath,candidate.SourcePath,StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private int ReplacePartReferences(PartDefinition current,PartDefinition updated)
    {
        if(Layout==null)return 0;
        int changed=0;
        foreach(var sheet in Layout.Sheets)
        for(int i=0;i<sheet.Placements.Count;i++)
            if(ReferenceEquals(sheet.Placements[i].Part,current))
            {
                sheet.Placements[i]=sheet.Placements[i] with{Part=updated};
                changed++;
            }
        return changed;
    }

    public LayoutCommandResult Move(int sheetIndex,IReadOnlyCollection<int> indices,
        double deltaX,double deltaY,bool allowDraft=true)
    {
        if(Layout==null)return LayoutCommandResult.Fail("Раскладка не создана.");
        if(indices.Count==0)return LayoutCommandResult.Fail("Нет выбранных деталей.");
        var before=Stamp();
        var ids=IdsAt(sheetIndex,indices);
        if(!LayoutGroupCommands.Translate(Layout,sheetIndex,indices,deltaX,deltaY,
            out var reason,out _,allowDraft))
            return LayoutCommandResult.Fail(reason);
        Record("move",$"Сдвиг {indices.Count} дет.: X={Fmt(deltaX)}, Y={Fmt(deltaY)} мм",
            ids,before);
        return LayoutCommandResult.Success;
    }

    public LayoutCommandResult Rotate(int sheetIndex,IReadOnlyCollection<int> indices,
        double degrees,bool individually=false,bool allowDraft=true)
    {
        if(Layout==null)return LayoutCommandResult.Fail("Раскладка не создана.");
        if(indices.Count==0)return LayoutCommandResult.Fail("Нет выбранных деталей.");
        var before=Stamp();
        var ids=IdsAt(sheetIndex,indices);
        if(!LayoutGroupCommands.Rotate(Layout,sheetIndex,indices,degrees,
            indices.Count>1&&!individually,out var reason,out _,allowDraft))
            return LayoutCommandResult.Fail(reason);
        Record("rotate",$"Поворот {indices.Count} дет. на {Fmt(degrees)}°",ids,before);
        return LayoutCommandResult.Success;
    }

    public LayoutCommandResult RotateAround(int sheetIndex,IReadOnlyCollection<int> indices,
        double degrees,double pivotX,double pivotY,bool allowDraft=true)
    {
        if(Layout==null)return LayoutCommandResult.Fail("Раскладка не создана.");
        if(indices.Count==0)return LayoutCommandResult.Fail("Нет выбранных деталей.");
        if(!double.IsFinite(degrees)||!double.IsFinite(pivotX)||!double.IsFinite(pivotY))
            return LayoutCommandResult.Fail("Недопустимый угол или точка вращения.");
        var before=Stamp();
        var ids=IdsAt(sheetIndex,indices);
        if(!LayoutGroupCommands.RotateAroundPoint(Layout,sheetIndex,indices,degrees,pivotX,pivotY,out var reason,out _,allowDraft))
            return LayoutCommandResult.Fail(reason);
        Record("rotate",$"Поворот {indices.Count} дет. на {Fmt(degrees)}° вокруг ({Fmt(pivotX)}, {Fmt(pivotY)})",ids,before);
        return LayoutCommandResult.Success;
    }

    public LayoutCommandResult Mirror(int sheetIndex,IReadOnlyCollection<int> indices,
        bool allowDraft=true)
    {
        if(Layout==null)return LayoutCommandResult.Fail("Раскладка не создана.");
        if(indices.Count==0)return LayoutCommandResult.Fail("Нет выбранных деталей.");
        var before=Stamp();
        var ids=IdsAt(sheetIndex,indices);
        if(!LayoutGroupCommands.Mirror(Layout,sheetIndex,indices,indices.Count>1,
            out var reason,out _,allowDraft))
            return LayoutCommandResult.Fail(reason);
        Record("mirror",$"Зеркальное отражение {indices.Count} дет.",ids,before);
        return LayoutCommandResult.Success;
    }

    public LayoutCommandResult Align(int sheetIndex,IReadOnlyCollection<int> indices,
        int anchorIndex,LayoutAlignment alignment,bool allowDraft=true)
    {
        if(Layout==null)return LayoutCommandResult.Fail("Раскладка не создана.");
        if(indices.Count<2)return LayoutCommandResult.Fail("Нужно минимум две детали.");
        var before=Stamp();
        var ids=IdsAt(sheetIndex,indices);
        if(!LayoutGroupCommands.Align(Layout,sheetIndex,indices,anchorIndex,alignment,
            out var reason,out _,allowDraft))
            return LayoutCommandResult.Fail(reason);
        Record("align",$"Выравнивание {indices.Count} деталей: {alignment}",ids,before);
        return LayoutCommandResult.Success;
    }

    public LayoutCommandResult Distribute(int sheetIndex,IReadOnlyCollection<int> indices,
        LayoutDistribution axis,bool allowDraft=true)
    {
        if(Layout==null)return LayoutCommandResult.Fail("Раскладка не создана.");
        if(indices.Count<3)return LayoutCommandResult.Fail("Нужно минимум три детали.");
        var before=Stamp();
        var ids=IdsAt(sheetIndex,indices);
        if(!LayoutGroupCommands.Distribute(Layout,sheetIndex,indices,axis,
            out var reason,out _,allowDraft))
            return LayoutCommandResult.Fail(reason);
        Record("distribute",$"Равные интервалы: {axis}, {indices.Count} деталей",ids,before);
        return LayoutCommandResult.Success;
    }

    public int CreateSheet()
    {
        if(Layout==null)return -1;
        var before=Stamp();
        int index=Layout.Sheets.Count;
        Layout.Sheets.Add(new NestingSheet{Index=index});
        Record("sheet-add",$"Создан лист {index+1}",Array.Empty<Guid>(),before);
        return index;
    }

    public LayoutCommandResult Transfer(int sheetIndex,IReadOnlyCollection<int> indices,
        int destination)
    {
        if(Layout==null)return LayoutCommandResult.Fail("Раскладка не создана.");
        if(indices.Count==0)return LayoutCommandResult.Fail("Нет выбранных деталей.");
        if(destination<0||destination>=Layout.Sheets.Count||destination==sheetIndex)
            return LayoutCommandResult.Fail("Неверный лист назначения.");
        var sourceSheet=Layout.Sheets.Single(s=>s.Index==sheetIndex);
        var targetSheet=Layout.Sheets.Single(s=>s.Index==destination);
        var source=sourceSheet.Placements;
        var target=targetSheet.Placements;
        var moving=indices.Order().Select(i=>source[i]).ToArray();
        if(targetSheet.ThicknessMm>0)
        {
            var mismatch=moving.FirstOrDefault(p=>p.Part.ThicknessMm>0 && Math.Abs(p.Part.ThicknessMm-targetSheet.ThicknessMm)>0.05);
            if(mismatch!=null)
                return LayoutCommandResult.Fail(CoreLoc.T(
                    $"Толщина детали «{mismatch.Part.Name}» ({mismatch.Part.ThicknessMm:0.##} мм) не совпадает с толщиной листа {destination+1} ({targetSheet.ThicknessMm:0.##} мм).",
                    $"Part \"{mismatch.Part.Name}\" thickness ({mismatch.Part.ThicknessMm:0.##} mm) does not match sheet {destination+1} thickness ({targetSheet.ThicknessMm:0.##} mm)."));
        }
        else if(target.Count==0)
        {
            var thks=moving.Where(p=>p.Part.ThicknessMm>0).Select(p=>Math.Round(p.Part.ThicknessMm,3)).Distinct().ToArray();
            if(thks.Length==1)
            {
                targetSheet.ThicknessMm=thks[0];
                targetSheet.Material=moving.First(p=>p.Part.ThicknessMm>0).Part.Material;
            }
        }
        var before=Stamp();
        var ids=moving.Select(p=>p.Id).ToArray();
        foreach(int i in indices.OrderDescending())source.RemoveAt(i);
        foreach(var placement in moving)target.Add(placement with{SheetIndex=destination});
        Record("transfer",$"Перенесено {moving.Length} деталей на лист {destination+1}",
            ids,before);
        return LayoutCommandResult.Success;
    }

    public LayoutCommandResult SetSheetThickness(int sheetIndex,double thicknessMm)
    {
        if(Layout==null)return LayoutCommandResult.Fail("Раскладка не создана.");
        var sheet=Layout.Sheets.SingleOrDefault(s=>s.Index==sheetIndex);
        if(sheet==null)return LayoutCommandResult.Fail("Лист не найден.");
        double clean=double.IsFinite(thicknessMm)&&thicknessMm>0?Math.Round(thicknessMm,3):0;
        if(clean>0)
        {
            var mismatch=sheet.Placements.FirstOrDefault(p=>p.Part.ThicknessMm>0 && Math.Abs(p.Part.ThicknessMm-clean)>0.05);
            if(mismatch!=null)
                return LayoutCommandResult.Fail(CoreLoc.T(
                    $"На листе {sheetIndex+1} уже есть деталь «{mismatch.Part.Name}» толщиной {mismatch.Part.ThicknessMm:0.##} мм.",
                    $"Sheet {sheetIndex+1} already contains part \"{mismatch.Part.Name}\" with thickness {mismatch.Part.ThicknessMm:0.##} mm."));
        }
        if(Math.Abs(sheet.ThicknessMm-clean)<=1e-6)return LayoutCommandResult.Success;
        var before=Stamp();
        sheet.ThicknessMm=clean;
        Record("sheet-thickness",clean>0?$"Толщина листа {sheetIndex+1}: {clean:0.##} мм":$"Толщина листа {sheetIndex+1} сброшена",Array.Empty<Guid>(),before);
        return LayoutCommandResult.Success;
    }

    /// <summary>Removes the specified sheet; any placements on it are moved to <paramref name="transferSheetIndex"/>.</summary>
    public LayoutCommandResult RemoveSheet(int sheetIndex,int transferSheetIndex=-1)
    {
        if(Layout==null)return LayoutCommandResult.Fail("Раскладка не создана.");
        if(Layout.Sheets.Count<=1)return LayoutCommandResult.Fail("Нельзя удалить единственный лист раскладки.");
        if(sheetIndex<0||sheetIndex>=Layout.Sheets.Count)
            return LayoutCommandResult.Fail("Лист не найден.");

        var removedSheet=Layout.Sheets[sheetIndex];
        Guid[] movedIds=Array.Empty<Guid>();
        int destIndex=transferSheetIndex;
        if(removedSheet.Placements.Count>0)
        {
            if(destIndex<0)destIndex=sheetIndex>0?sheetIndex-1:1;
            if(destIndex<0||destIndex>=Layout.Sheets.Count||destIndex==sheetIndex)
                return LayoutCommandResult.Fail("Неверный лист назначения для переноса деталей.");
        }

        var before=Stamp();
        if(removedSheet.Placements.Count>0)
        {
            movedIds=removedSheet.Placements.Select(p=>p.Id).ToArray();
            var targetList=Layout.Sheets[destIndex].Placements;
            foreach(var p in removedSheet.Placements)
                targetList.Add(p with{SheetIndex=destIndex});
        }

        Layout.Sheets.RemoveAt(sheetIndex);
        for(int i=0;i<Layout.Sheets.Count;i++)
        {
            var sh=Layout.Sheets[i];
            if(sh.Index!=i||sh.Placements.Any(p=>p.SheetIndex!=i))
            {
                var reindexed=new NestingSheet{Index=i,ThicknessMm=sh.ThicknessMm,Material=sh.Material};
                foreach(var p in sh.Placements)
                    reindexed.Placements.Add(p with{SheetIndex=i});
                reindexed.Graphics.AddRange(sh.Graphics);
                Layout.Sheets[i]=reindexed;
            }
        }

        int finalDest=movedIds.Length>0?(destIndex>sheetIndex?destIndex-1:destIndex):-1;
        string desc=movedIds.Length>0
            ?$"Удалён лист {sheetIndex+1}, перенесено деталей: {movedIds.Length} на лист {finalDest+1}"
            :$"Удалён пустой лист {sheetIndex+1}";
        Record("sheet-remove",desc,movedIds,before);
        return LayoutCommandResult.Success;
    }

    private Guid[] IdsAt(int sheetIndex,IReadOnlyCollection<int> indices)
    {
        if(Layout==null)return Array.Empty<Guid>();
        var sheet=Layout.Sheets.FirstOrDefault(s=>s.Index==sheetIndex);
        if(sheet==null)return Array.Empty<Guid>();
        var ids=new List<Guid>();
        foreach(int i in indices)
            if(i>=0&&i<sheet.Placements.Count)ids.Add(sheet.Placements[i].Id);
        return ids.ToArray();
    }

    private void Record(string kind,string description,IEnumerable<Guid> placementIds,
        LayoutStateStamp before,bool accepted=true,string? note=null)
    {
        var after=Stamp();
        bool valid=Layout!=null&&LayoutSafety.ValidateAll(Layout,out _);
        journal.Add(new LayoutOperationRecord(++sequence,DateTimeOffset.UtcNow,kind,
            description,placementIds.ToArray(),before.Revision,after.Revision,
            before.Metrics,after.Metrics,valid,accepted,note));
        if(journal.Count>MaxJournalEntries)
            journal.RemoveRange(0,journal.Count-MaxJournalEntries);
    }

    /// <summary>Revision of an arbitrary parts/layout pair. Used for experiment
    /// copies so their revision is comparable with the live session.</summary>
    public static string ComputeRevision(IReadOnlyList<PartDefinition> parts,NestingResult? layout)
    {
        var text=new StringBuilder("nesting-revision-v1\n");
        if(layout==null){text.Append("layout=none\n");}
        else
        {
            var o=layout.Options;
            text.Append("options=").Append(Fmt(o.SheetWidthMm)).Append(',')
                .Append(Fmt(o.SheetHeightMm)).Append(',').Append(Fmt(o.GapMm)).Append(',')
                .Append(Fmt(o.MarginMm)).Append('\n');
            var indexes=new Dictionary<PartDefinition,int>(ReferenceEqualityComparer.Instance);
            for(int i=0;i<parts.Count;i++)indexes[parts[i]]=i;
            text.Append("parts=").Append(parts.Count).Append('\n');
            for(int i=0;i<parts.Count;i++)
            {
                var p=parts[i];
                text.Append(i).Append('|').Append(p.Quantity).Append('|')
                    .Append(p.Material).Append('|').Append(Fmt(p.ThicknessMm)).Append('|')
                    .Append(p.AllowAutoMirror?1:0).Append('\n');
            }
            foreach(var sheet in layout.Sheets.OrderBy(s=>s.Index))
            {
                text.Append("sheet=").Append(sheet.Index).Append('\n');
                foreach(var p in sheet.Placements)
                {
                    text.Append(p.Id.ToString("N")).Append('|')
                        .Append(indexes.TryGetValue(p.Part,out int index)?index:-1).Append('|')
                        .Append(p.Instance).Append('|').Append(Fmt(p.OriginX)).Append('|')
                        .Append(Fmt(p.OriginY)).Append('|').Append(Fmt(p.RotationDegrees))
                        .Append('|').Append(p.Mirrored?1:0).Append('\n');
                }
            }
        }
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static string Fmt(double value)=>
        value.ToString("0.####",CultureInfo.InvariantCulture);
}
