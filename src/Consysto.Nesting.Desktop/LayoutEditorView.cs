using Consysto.Nesting.Core;
using Consysto.FlatPattern.Geometry;
using System.Drawing.Drawing2D;

namespace Consysto.Nesting.Desktop;

/// <summary>Interactive multi-part CAD selection and manual nesting editor.</summary>
internal sealed class LayoutEditorView:Panel
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public NestingResult? Data {get;set;}
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Sheet {get;set;}
    public int SelectedIndex {get;private set;}=-1;
    public IReadOnlyList<int> SelectedIndices=>selected.Order().ToArray();
    public int SelectionCount=>selected.Count;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Action<string>? Notify {get;set;}
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Action? Changed {get;set;}
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<bool>? ConfirmMirror {get;set;}
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Action<PartDefinition>? FocusPartInList {get;set;}
    public bool CurrentValid {get;private set;}=true;
    /// <summary>When true (a proposal from the agent awaits a decision) every
    /// mutating command is refused; panning, zoom and selection stay alive.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ReviewMode {get;set;}
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ColorByPart {get;set;}
    private HashSet<int> invalidParts=new();
    private const int MaxFillShapeCacheEntries = 512;
    private readonly Dictionary<(PartDefinition Part,long Angle100,bool Mirrored),NestingShape?> fillShapeCache=new(PartTupleComparers.PartLongBool);
    public void ClearRenderCaches() { fillShapeCache.Clear(); }

    private readonly HashSet<int> selected=new();
    private sealed record EditSnapshot(
        NestingOptions Options,
        NestingOptions?[] SheetOptions,
        NestingPlacement[][] Sheets,SheetGraphicItem[][] SheetGraphics,int ActiveSheet,int[] Selected,int ActiveIndex,
        PartDefinition[]? Parts,Dictionary<string,LayerOperation>[]? Maps,
        NestingPlacement[]? Clipboard,bool ClipboardCut);
    private readonly Stack<EditSnapshot> undo=new();
    private EditSnapshot? dragSnapshot;
    private NestingPlacement[]? clipboard;
    private bool clipboardCut;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public List<PartDefinition>? SourceParts {get;set;}
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public List<Dictionary<string,LayerOperation>>? SourceMappings {get;set;}
    /// <summary>Domain command layer shared with the optimizer and MCP.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public LayoutSession? Session {get;set;}
    public bool HasPendingCut=>clipboardCut && clipboard is {Length:>0};
    public bool CanUndo=>undo.Count>0;
    public bool HasClipboard=>clipboard is {Length:>0};

    private EditSnapshot CaptureState()
    {
        if(Data==null)throw new InvalidOperationException("No layout");
        return new EditSnapshot(
            Data.Options,
            Data.Sheets.Select(s=>s.Options).ToArray(),
            Data.Sheets.Select(s=>s.Placements.ToArray()).ToArray(),
            Data.Sheets.Select(s=>s.Graphics.ToArray()).ToArray(),
            Sheet,
            selected.ToArray(),SelectedIndex,SourceParts?.ToArray(),
            SourceMappings?.Select(m=>new Dictionary<string,LayerOperation>(m,
                StringComparer.OrdinalIgnoreCase)).ToArray(),
            clipboard?.ToArray(),clipboardCut);
    }
    private void Restore(EditSnapshot snap)
    {
        if(Data==null)return;
        Data.Options=snap.Options;
        while(Data.Sheets.Count>snap.Sheets.Length)
            Data.Sheets.RemoveAt(Data.Sheets.Count-1);
        while(Data.Sheets.Count<snap.Sheets.Length)
            Data.Sheets.Add(new NestingSheet{Index=Data.Sheets.Count});
        for(int i=0;i<snap.Sheets.Length;i++)
        {
            if(i<snap.SheetOptions.Length)
                Data.Sheets[i].Options=snap.SheetOptions[i];
            Data.Sheets[i].Placements.Clear();
            Data.Sheets[i].Placements.AddRange(snap.Sheets[i]);
            Data.Sheets[i].Graphics.Clear();
            if(i<snap.SheetGraphics.Length)
                Data.Sheets[i].Graphics.AddRange(snap.SheetGraphics[i]);
        }
        if(SourceParts!=null&&snap.Parts!=null)
        {
            SourceParts.Clear();SourceParts.AddRange(snap.Parts);
        }
        if(SourceMappings!=null&&snap.Maps!=null)
        {
            SourceMappings.Clear();SourceMappings.AddRange(snap.Maps);
        }
        clipboard=snap.Clipboard?.ToArray();clipboardCut=snap.ClipboardCut;
        Sheet=snap.ActiveSheet;
        selected.Clear();foreach(int i in snap.Selected)selected.Add(i);
        SelectedIndex=snap.ActiveIndex;
        Revalidate();
        Changed?.Invoke();Invalidate();
    }
    public IReadOnlyCollection<int> ProblemIndices=>invalidParts.ToArray();
    public IReadOnlyCollection<int> ConflictIndices=>conflictParts.ToArray();
    private HashSet<int> conflictParts=new();

    public void Revalidate()
    {
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count)
        {
            CurrentValid=Data==null;
            invalidParts.Clear();conflictParts.Clear();
            return;
        }
        CurrentValid=LayoutSafety.Validate(Data,Sheet,out _);
        if(CurrentValid)
        {
            invalidParts.Clear();conflictParts.Clear();
        }
        else
        {
            var issues=LayoutSafety.InspectIssues(Data,Sheet);
            conflictParts=new HashSet<int>(issues.Conflicting);
            invalidParts=issues.AllParts();
        }
    }    private IReadOnlyList<PlacementSnapshot>? dragOriginal;
    private LayoutStateStamp? dragStamp;
    private bool dragging,boxing,panning,addSelection;
    private Point dragStart,frameEnd,panStart;
    private double zoom=1,panX,panY;

    public LayoutEditorView()
    {
        DoubleBuffered=true;TabStop=true;
        SetStyle(ControlStyles.Selectable,true);
        Cursor=Cursors.Cross;
    }
    public void ResetSelection()
    {
        selected.Clear();SelectedIndex=-1;dragging=false;boxing=false;dragOriginal=null;
        Revalidate();Changed?.Invoke();Invalidate();
    }
    public void ClearHistory()
    {
        undo.Clear();dragSnapshot=null;dragStamp=null;clipboard=null;clipboardCut=false;zoom=1;panX=panY=0;fillShapeCache.Clear();ResetSelection();
    }
    public void SelectAll()
    {
        if(Data==null)return;
        selected.Clear();
        for(int i=0;i<Data.Sheets[Sheet].Placements.Count;i++)selected.Add(i);
        SelectedIndex=selected.Count>0?selected.Max():-1;
        Changed?.Invoke();Invalidate();ReportSelection();
    }
    public int SelectByPart(PartDefinition part)
    {
        selected.Clear();
        SelectedIndex=-1;
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count)
        {
            Invalidate();
            return 0;
        }
        var list=Data.Sheets[Sheet].Placements;
        for(int i=0;i<list.Count;i++)
        {
            if(ReferenceEquals(list[i].Part,part))
                selected.Add(i);
        }
        if(selected.Count>0)SelectedIndex=selected.Max();
        Invalidate();
        return selected.Count;
    }

    public int HitTestWorld(double worldX, double worldY, double toleranceMm)
    {
        if (Data == null || Data.Sheets.Count == 0) return -1;
        int safeSheet = Math.Clamp(Sheet, 0, Data.Sheets.Count - 1);
        var placements = Data.Sheets[safeSheet].Placements;
        double tol = Math.Max(0.05, toleranceMm);
        try
        {
            for (int i = placements.Count - 1; i >= 0; i--)
                if (LayoutSelection.Hit(placements[i], worldX, worldY, tol))
                    return i;
        }
        catch { }
        return -1;
    }

    public void ApplyWorldClickSelection(int hitIndex, bool additive)
    {
        if (Data == null || Sheet < 0 || Sheet >= Data.Sheets.Count) return;
        var placements = Data.Sheets[Sheet].Placements;
        if (hitIndex < 0 || hitIndex >= placements.Count)
        {
            if (!additive) { selected.Clear(); SelectedIndex = -1; }
            ReportSelection();
            Changed?.Invoke();
            Invalidate();
            return;
        }
        if (additive)
        {
            if (!selected.Add(hitIndex)) selected.Remove(hitIndex);
            SelectedIndex = selected.Contains(hitIndex) ? hitIndex : (selected.Count > 0 ? selected.Max() : -1);
        }
        else
        {
            selected.Clear();
            selected.Add(hitIndex);
            ExpandSelectionToCombinedGroups(placements);
            SelectedIndex = hitIndex;
        }
        ReportSelection();
        Changed?.Invoke();
        Invalidate();
    }

    public int SelectWorldBox(double x1, double y1, double x2, double y2, bool windowFull, bool additive)
    {
        if (Data == null || Sheet < 0 || Sheet >= Data.Sheets.Count) return 0;
        if (!additive) { selected.Clear(); SelectedIndex = -1; }
        var region = FrameBounds((x1, y1), (x2, y2));
        var list = Data.Sheets[Sheet].Placements;
        try
        {
            for (int i = 0; i < list.Count; i++)
            {
                bool found = windowFull ? LayoutSelection.Window(list[i], region) : LayoutSelection.Crosses(list[i], region);
                if (found) selected.Add(i);
            }
            if (selected.Count > 0) SelectedIndex = selected.Max();
            Notify?.Invoke((windowFull ? AppLoc.T("Оконное", "Window") : AppLoc.T("Секущее", "Crossing")) + AppLoc.T(" выделение: ", " selection: ") + selected.Count + AppLoc.T(" деталей.", " part(s)."));
        }
        catch (Exception ex) { Notify?.Invoke(AppLoc.T("Ошибка рамочного выделения: ", "Box selection error: ") + ex.Message); }
        Changed?.Invoke();
        Invalidate();
        return selected.Count;
    }

    public bool ValidateWorldDragOffset(double dxMm, double dyMm)
    {
        if (Data == null || Sheet < 0 || Sheet >= Data.Sheets.Count || selected.Count == 0) return true;
        var list = Data.Sheets[Sheet].Placements;
        var snap = LayoutGroupCommands.Snapshot(Data, Sheet, selected);
        try
        {
            foreach (var entry in snap)
                list[entry.Index] = entry.Before with { OriginX = entry.Before.OriginX + dxMm, OriginY = entry.Before.OriginY + dyMm };
            return QuickValidateDragged(Data, Sheet, selected);
        }
        finally
        {
            foreach (var entry in snap)
                list[entry.Index] = entry.Before;
        }
    }

    public bool CommitWorldDrag(double dxMm, double dyMm)
    {
        if (ReviewMode || Data == null || Sheet < 0 || Sheet >= Data.Sheets.Count || selected.Count == 0) return false;
        if (Math.Abs(dxMm) < 1e-6 && Math.Abs(dyMm) < 1e-6) return false;
        var snapBefore = CaptureState();
        var stampBefore = Session?.Stamp();
        var list = Data.Sheets[Sheet].Placements;
        var movedEntries = LayoutGroupCommands.Snapshot(Data, Sheet, selected);
        foreach (var entry in movedEntries)
            list[entry.Index] = entry.Before with { OriginX = entry.Before.OriginX + dxMm, OriginY = entry.Before.OriginY + dyMm };
        undo.Push(snapBefore);
        if (Session != null && stampBefore is { } b)
            Session.RecordChange("drag", AppLoc.T($"Перенос {movedEntries.Count} дет.", $"Moved {movedEntries.Count} part(s)"),
                selected.Order().Select(i => list[i].Id), b);
        Revalidate();
        Notify?.Invoke(CurrentValid
            ? AppLoc.T($"Перемещено деталей: {movedEntries.Count}. Ctrl+Z — отмена.", $"Moved {movedEntries.Count} part(s). Ctrl+Z to undo.")
            : AppLoc.T("Черновое пересечение оставлено: исправьте его до экспорта DXF.", "Draft overlap kept: fix before DXF export."));
        Changed?.Invoke();
        Invalidate();
        return true;
    }

    public void FitSheet(){zoom=1;panX=panY=0;Invalidate();}
    public void FitSelection()
    {
        if(Data==null||selected.Count==0){FitSheet();return;}
        var list=Data.Sheets[Sheet].Placements;
        var bounds=selected.Select(i=>PlacementGeometry.PlacedCutBounds(list[i])).ToArray();
        double x1=bounds.Min(b=>b.MinX),x2=bounds.Max(b=>b.MaxX),
               y1=bounds.Min(b=>b.MinY),y2=bounds.Max(b=>b.MaxY);
        var o=Data.OptionsFor(Sheet);
        double baseScale=Math.Min((Width-56)/o.SheetWidthMm,(Height-70)/o.SheetHeightMm);
        if(baseScale<=0)return;
        zoom=Math.Clamp(Math.Min((Width-65)/Math.Max(1,x2-x1),(Height-85)/Math.Max(1,y2-y1))/baseScale,0.5,20);
        double sc=baseScale*zoom;
        panX=Width/2d-((Width-o.SheetWidthMm*baseScale)/2+(x1+x2)/2*sc);
        panY=Height/2d-((Height-o.SheetHeightMm*baseScale)/2+(o.SheetHeightMm-(y1+y2)/2)*sc);
        Invalidate();
    }

    private void ReportSelection()
    {
        if(selected.Count>0)Notify?.Invoke(AppLoc.T($"Выбрано деталей: {selected.Count}. Можно перемещать, поворачивать и выравнивать группу.", $"Selected {selected.Count} part(s). Drag, rotate, or align selection."));
        else Notify?.Invoke(AppLoc.T("Выделение снято.", "Selection cleared."));
    }

    public bool RotateSelected(double degrees,bool individually=false)
    {
        if(ReviewMode||Data==null||selected.Count==0||dragging||boxing)return false;
        var beforeState=CaptureState();
        bool ok;string reason;
        if(Session!=null)
        {
            var outcome=Session.Rotate(Sheet,selected.ToArray(),degrees,individually,true);
            ok=outcome.Ok;reason=outcome.Reason;
        }
        else
            ok=LayoutGroupCommands.Rotate(Data,Sheet,selected,degrees,
                selected.Count>1&&!individually,out reason,out _,true);
        if(ok){undo.Push(beforeState);Notify?.Invoke(AppLoc.T($"Поворот {selected.Count} дет. на {degrees:0.##}° · Ctrl+Z — отмена", $"Rotated {selected.Count} part(s) by {degrees:0.##}° · Ctrl+Z to undo"));}
        else Notify?.Invoke(AppLoc.T("Поворот отклонён: ", "Rotation rejected: ")+reason);
        Revalidate();Changed?.Invoke();Invalidate();return ok;
    }
    public bool RotateSelectedAround(double degrees,double pivotX,double pivotY)
    {
        if(ReviewMode||Data==null||selected.Count==0||dragging||boxing)return false;
        if(!double.IsFinite(degrees)||!double.IsFinite(pivotX)||!double.IsFinite(pivotY))return false;
        var beforeState=CaptureState();
        bool ok;string reason;
        if(Session!=null)
        {
            var outcome=Session.RotateAround(Sheet,selected.ToArray(),degrees,pivotX,pivotY,true);
            ok=outcome.Ok;reason=outcome.Reason;
        }
        else
            ok=LayoutGroupCommands.RotateAroundPoint(Data,Sheet,selected,degrees,pivotX,pivotY,out reason,out _,true);
        if(ok){undo.Push(beforeState);Notify?.Invoke(AppLoc.T($"Поворот {selected.Count} дет. на {degrees:0.##}° · Ctrl+Z — отмена", $"Rotated {selected.Count} part(s) by {degrees:0.##}° · Ctrl+Z to undo"));}
        else Notify?.Invoke(AppLoc.T("Поворот отклонён: ", "Rotation rejected: ")+reason);
        Revalidate();Changed?.Invoke();Invalidate();return ok;
    }
    public bool MoveSelected(double dx,double dy)
    {
        if(ReviewMode||Data==null||selected.Count==0||dragging||boxing)return false;
        var beforeState=CaptureState();
        bool ok;string reason;
        if(Session!=null)
        {
            var outcome=Session.Move(Sheet,selected.ToArray(),dx,dy,true);
            ok=outcome.Ok;reason=outcome.Reason;
        }
        else
            ok=LayoutGroupCommands.Translate(Data,Sheet,selected,dx,dy,out reason,out _,true);
        if(ok){undo.Push(beforeState);Notify?.Invoke(AppLoc.T($"Сдвиг {selected.Count} деталей: X={dx:0.##}, Y={dy:0.##} мм", $"Nudged {selected.Count} part(s): X={dx:0.##}, Y={dy:0.##} mm"));}
        else Notify?.Invoke(AppLoc.T("Сдвиг отклонён: ", "Move rejected: ")+reason);
        Revalidate();Changed?.Invoke();Invalidate();return ok;
    }
    public bool AlignSelected(LayoutAlignment alignment)
    {
        if(ReviewMode||Data==null||selected.Count<2)return false;
        var beforeState=CaptureState();
        bool ok;string reason;
        if(Session!=null)
        {
            var outcome=Session.Align(Sheet,selected.ToArray(),SelectedIndex,alignment,true);
            ok=outcome.Ok;reason=outcome.Reason;
        }
        else
            ok=LayoutGroupCommands.Align(Data,Sheet,selected,SelectedIndex,alignment,out reason,out _,true);
        if(ok){undo.Push(beforeState);Notify?.Invoke(AppLoc.T($"Выравнивание {selected.Count} деталей по опорной: {alignment}", $"Aligned {selected.Count} part(s): {alignment}"));}
        else Notify?.Invoke(AppLoc.T("Выравнивание отклонено: ", "Alignment rejected: ")+reason);
        Revalidate();Changed?.Invoke();Invalidate();return ok;
    }
    public bool DistributeSelected(LayoutDistribution axis)
    {
        if(ReviewMode||Data==null||selected.Count<3)return false;
        var beforeState=CaptureState();
        bool ok;string reason;
        if(Session!=null)
        {
            var outcome=Session.Distribute(Sheet,selected.ToArray(),axis,true);
            ok=outcome.Ok;reason=outcome.Reason;
        }
        else
            ok=LayoutGroupCommands.Distribute(Data,Sheet,selected,axis,out reason,out _,true);
        if(ok){undo.Push(beforeState);Notify?.Invoke(AppLoc.T($"Равные интервалы: {axis}, {selected.Count} деталей", $"Distributed evenly ({axis}): {selected.Count} part(s)"));}
        else Notify?.Invoke(AppLoc.T("Распределение отклонено: ", "Distribution rejected: ")+reason);
        Revalidate();Changed?.Invoke();Invalidate();return ok;
    }
    public bool MirrorSelected()
    {
        if(ReviewMode||Data==null||selected.Count==0||dragging||boxing)return false;
        var old=CaptureState();
        bool ok;string reason;
        if(Session!=null)
        {
            var outcome=Session.Mirror(Sheet,selected.ToArray(),true);
            ok=outcome.Ok;reason=outcome.Reason;
        }
        else
            ok=LayoutGroupCommands.Mirror(Data,Sheet,selected,selected.Count>1,
                out reason,out _,true);
        if(ok)
        {
            undo.Push(old);
            Notify?.Invoke(AppLoc.T("Зеркальное отражение выполнено. Проверьте технологическую допустимость.", "Mirrored selection. Verify process compatibility."));
        }
        else Notify?.Invoke(AppLoc.T("Зеркалирование не выполнено: ", "Mirror failed: ")+reason);
        Revalidate();Changed?.Invoke();Invalidate();
        return ok;
    }
    public bool RotateSheets90(bool clockwise=true)
    {
        if(ReviewMode||Data==null||Data.Sheets.Count==0)return false;
        var old=CaptureState();
        var stamp=Session?.Stamp();
        LayoutGroupCommands.RotateAllSheets90(Data,clockwise);
        undo.Push(old);
        var curOpt=Data.OptionsFor(Sheet);
        if(Session!=null&&stamp is { } before)
            Session.RecordChange("sheet-rotate",
                AppLoc.T(
                    $"Поворот листов на {(clockwise?"90° ↷":"90° ↶")} ({curOpt.SheetWidthMm:0} × {curOpt.SheetHeightMm:0} мм)",
                    $"Sheets rotated {(clockwise?"90° CW":"90° CCW")} ({curOpt.SheetWidthMm:0} × {curOpt.SheetHeightMm:0} mm)"),
                Data.Sheets.SelectMany(s=>s.Placements).Select(p=>p.Id),before);
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke(AppLoc.T(
            $"Листы повёрнуты на 90° ({curOpt.SheetWidthMm:0} × {curOpt.SheetHeightMm:0} мм) · Ctrl+Z — отмена",
            $"Sheets rotated 90° ({curOpt.SheetWidthMm:0} × {curOpt.SheetHeightMm:0} mm) · Ctrl+Z to undo"));
        return true;
    }

    public bool RotateGroupSheets90(string material, double thicknessMm, bool clockwise=true)
    {
        if(ReviewMode||Data==null||Data.Sheets.Count==0)return false;
        var targets=Data.Sheets.Where(sh=>
            string.Equals(sh.Material.Trim(),material.Trim(),StringComparison.OrdinalIgnoreCase)&&
            Math.Abs(sh.ThicknessMm-thicknessMm)<0.05).ToList();
        if(targets.Count==0)
            targets=Data.Sheets.Where(sh=>string.IsNullOrWhiteSpace(sh.Material)&&sh.ThicknessMm<=0).ToList();
        if(targets.Count==0)return false;
        var old=CaptureState();
        var stamp=Session?.Stamp();
        foreach(var sh in targets)
        {
            if(sh.Options==null) sh.Options=Data.Options;
            LayoutGroupCommands.RotateSheet90(Data,sh,clockwise);
        }
        if(targets.Count==Data.Sheets.Count)
            Data.Options=Data.Options with {SheetWidthMm=Data.Options.SheetHeightMm,SheetHeightMm=Data.Options.SheetWidthMm};
        undo.Push(old);
        var curOpt=Data.OptionsFor(targets[0]);
        if(Session!=null&&stamp is { } before)
            Session.RecordChange("sheet-rotate",
                AppLoc.T(
                    $"Поворот листов ({material} {thicknessMm:0.#} мм) на {(clockwise?"90° ↷":"90° ↶")} ({curOpt.SheetWidthMm:0} × {curOpt.SheetHeightMm:0} мм)",
                    $"Sheets ({material} {thicknessMm:0.#} mm) rotated {(clockwise?"90° CW":"90° CCW")} ({curOpt.SheetWidthMm:0} × {curOpt.SheetHeightMm:0} mm)"),
                targets.SelectMany(s=>s.Placements).Select(p=>p.Id),before);
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke(AppLoc.T(
            $"Листы группы «{material} · {thicknessMm:0.#} мм» повёрнуты на 90° ({curOpt.SheetWidthMm:0} × {curOpt.SheetHeightMm:0} мм) · Ctrl+Z — отмена",
            $"Sheets for \"{material} · {thicknessMm:0.#} mm\" rotated 90° ({curOpt.SheetWidthMm:0} × {curOpt.SheetHeightMm:0} mm) · Ctrl+Z to undo"));
        return true;
    }

    public int CreateSheet()
    {
        if(ReviewMode||Data==null)return -1;
        var old=CaptureState();
        int index=Session?.CreateSheet()??-1;
        if(index<0)return -1;
        undo.Push(old);
        Sheet=index;selected.Clear();SelectedIndex=-1;
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke(AppLoc.T($"Создан лист {index+1}.", $"Created Sheet {index+1}."));
        return index;
    }

    public bool TransferSelectionToSheet(int destination)
    {
        if(ReviewMode||Data==null||selected.Count==0||destination<0||
           destination>=Data.Sheets.Count||destination==Sheet)return false;
        var old=CaptureState();
        int start=Data.Sheets[destination].Placements.Count;
        bool ok;
        string reason;
        if(Session!=null)
        {
            var outcome=Session.Transfer(Sheet,selected.ToArray(),destination);
            ok=outcome.Ok;reason=outcome.Reason;
        }
        else
        {
            var source=Data.Sheets[Sheet].Placements;
            var destinationList=Data.Sheets[destination].Placements;
            var moving=selected.Order().Select(i=>source[i]).ToArray();
            foreach(int i in selected.OrderDescending())source.RemoveAt(i);
            foreach(var p in moving)destinationList.Add(p with{SheetIndex=destination});
            ok=true;reason="";
        }
        if(!ok){Notify?.Invoke(AppLoc.T("Перенос отклонён: ", "Transfer rejected: ")+reason);return false;}
        undo.Push(old);
        Sheet=destination;selected.Clear();
        int end=Data.Sheets[destination].Placements.Count;
        for(int i=start;i<end;i++)selected.Add(i);
        SelectedIndex=selected.Count>0?selected.Max():-1;
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke(AppLoc.T($"Перенесено {end-start} деталей на лист {destination+1}. ", $"Moved {end-start} part(s) to Sheet {destination+1}. ")+
            (CurrentValid?"":AppLoc.T("Расположение пока содержит ошибки.", "Placement currently has errors.")));
        return true;
    }

    /// <summary>Creates a new empty sheet and immediately transfers selected placements there as one undoable step.</summary>
    public bool TransferSelectionToNewSheet()
    {
        if(ReviewMode||Data==null||selected.Count==0)return false;
        var old=CaptureState();
        int sourceSheet=Sheet;
        var sel=selected.Order().ToArray();
        int destination=Session?.CreateSheet()??-1;
        if(destination<0)return false;
        int start=Data.Sheets[destination].Placements.Count;
        var outcome=Session!.Transfer(sourceSheet,sel,destination);
        if(!outcome.Ok)
        {
            Restore(old);
            Notify?.Invoke(AppLoc.T("Перенос отклонён: ", "Transfer rejected: ")+outcome.Reason);
            return false;
        }
        undo.Push(old);
        Sheet=destination;selected.Clear();
        int end=Data.Sheets[destination].Placements.Count;
        for(int i=start;i<end;i++)selected.Add(i);
        SelectedIndex=selected.Count>0?selected.Max():-1;
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke(AppLoc.T($"Создан лист {destination+1}, перенесено деталей: {end-start}. ", $"Created Sheet {destination+1}, moved {end-start} part(s). ")+
            (CurrentValid?"":AppLoc.T("Расположение пока содержит ошибки.", "Placement currently has errors.")));
        return true;
    }

    /// <summary>Deletes a sheet, optionally transferring its placements to another sheet in one undoable step.</summary>
    public bool DeleteSheet(int sheetIndex,int? transferDestination=null)
    {
        if(ReviewMode||Data==null||Session==null||Data.Sheets.Count<=1||
           sheetIndex<0||sheetIndex>=Data.Sheets.Count)return false;
        var old=CaptureState();
        int movedCount=Data.Sheets[sheetIndex].Placements.Count;
        int destBefore=transferDestination??(sheetIndex>0?sheetIndex-1:1);
        var outcome=Session.RemoveSheet(sheetIndex,destBefore);
        if(!outcome.Ok)
        {
            Notify?.Invoke(AppLoc.T("Не удалось удалить лист: ", "Failed to delete sheet: ")+outcome.Reason);
            return false;
        }
        undo.Push(old);
        int nextSheet=movedCount>0
            ?(destBefore>sheetIndex?destBefore-1:destBefore)
            :Math.Clamp(Sheet>=sheetIndex&&Sheet>0?Sheet-1:Sheet,0,Data.Sheets.Count-1);
        Sheet=Math.Clamp(nextSheet,0,Data.Sheets.Count-1);
        selected.Clear();SelectedIndex=-1;
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke(movedCount>0
            ?AppLoc.T($"Лист {sheetIndex+1} удалён, детали перенесены на лист {Sheet+1}. Ctrl+Z — отмена.", $"Sheet {sheetIndex+1} deleted; parts moved to Sheet {Sheet+1}. Ctrl+Z to undo.")
            :AppLoc.T($"Пустой лист {sheetIndex+1} удалён. Ctrl+Z — отмена.", $"Empty Sheet {sheetIndex+1} deleted. Ctrl+Z to undo."));
        return true;
    }

    public void CopySelection()
    {
        if(Data==null||selected.Count==0)return;
        clipboard=selected.Order().Select(i=>Data.Sheets[Sheet].Placements[i]).ToArray();
        clipboardCut=false;
        Notify?.Invoke(AppLoc.T($"Скопировано {clipboard.Length} деталей. Ctrl+V вставит новые экземпляры.", $"Copied {clipboard.Length} part(s). Press Ctrl+V to paste."));
    }

    public void CutSelection()
    {
        if(ReviewMode||Data==null||selected.Count==0)return;
        var old=CaptureState();
        var stamp=Session?.Stamp();
        var source=Data.Sheets[Sheet].Placements;
        var removed=selected.Order().Select(i=>source[i]).ToArray();
        clipboard=removed;
        clipboardCut=true;
        foreach(var i in selected.OrderDescending())source.RemoveAt(i);
        selected.Clear();SelectedIndex=-1;undo.Push(old);
        if(Session!=null&&stamp is { } before)
            Session.RecordChange("cut",AppLoc.T($"Вырезано {removed.Length} деталей", $"Cut {removed.Length} part(s)"),
                removed.Select(p=>p.Id),before);
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke(AppLoc.T($"Вырезано {clipboard.Length} деталей. Переключите лист и нажмите Ctrl+V.", $"Cut {clipboard.Length} part(s). Switch sheet and press Ctrl+V."));
    }

    public bool PasteSelection()
    {
        if(ReviewMode||Data==null||clipboard is not {Length:>0})return false;
        if(!clipboardCut && (SourceParts==null||SourceMappings==null))
        {
            Notify?.Invoke(AppLoc.T("Копирование требует перечень исходных деталей.", "Copying requires the source parts list."));return false;
        }
        var old=CaptureState();
        var stamp=Session?.Stamp();
        var list=Data.Sheets[Sheet].Placements;
        var groupRemap=new Dictionary<Guid,Guid>();
        if(!clipboardCut)
        {
            var groupCounts=new Dictionary<Guid,int>();
            foreach(var item in clipboard)
                if(item.GroupId is { } g && g!=Guid.Empty)
                    groupCounts[g]=groupCounts.GetValueOrDefault(g)+1;
            foreach(var (g,cnt) in groupCounts)
                if(cnt>=2)groupRemap[g]=Guid.NewGuid();
        }
        int start=list.Count;
        foreach(var item in clipboard)
        {
            PartDefinition p=item.Part;
            if(!clipboardCut)
            {
                int index=SourceParts!.FindIndex(x=>ReferenceEquals(x,p));
                if(index<0){Restore(old);Notify?.Invoke(AppLoc.T("Источник копии не найден.", "Copy source not found."));return false;}
                // A duplicate is an independent 1-piece row: the requested quantity
                // increases, and project persistence remains exact and reversible.
                p=p with{Quantity=1};
                SourceParts.Add(p);
                SourceMappings!.Add(new Dictionary<string,LayerOperation>(SourceMappings[index],
                    StringComparer.OrdinalIgnoreCase));
            }
            Guid pastedId=clipboardCut?item.Id:Guid.NewGuid();
            Guid? pastedGroupId=clipboardCut
                ?item.GroupId
                :(item.GroupId is { } g && groupRemap.TryGetValue(g,out var ng)?ng:null);
            list.Add(item with {
                Id=pastedId,
                GroupId=pastedGroupId,
                Part=p,Instance=clipboardCut?item.Instance:1,SheetIndex=Sheet,
                OriginX=item.OriginX+(clipboardCut?0:20),
                OriginY=item.OriginY+(clipboardCut?0:20)
            });
        }
        if(clipboardCut){clipboard=null;clipboardCut=false;}
        undo.Push(old);
        selected.Clear();for(int i=start;i<list.Count;i++)selected.Add(i);
        SelectedIndex=selected.Count>0?selected.Max():-1;
        if(Session!=null&&stamp is { } before)
            Session.RecordChange("paste",AppLoc.T($"Вставлено {list.Count-start} деталей", $"Pasted {list.Count-start} part(s)"),
                list.Skip(start).Select(p=>p.Id),before);
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke(AppLoc.T($"Вставлено {list.Count-start} деталей. ", $"Pasted {list.Count-start} part(s). ")+
            (CurrentValid?"":AppLoc.T("Устраните пересечения перед экспортом.", "Resolve overlaps before export.")));
        return true;
    }
    public void AddGraphic(SheetGraphicItem item)
    {
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return;
        var old=CaptureState();
        Data.Sheets[Sheet].Graphics.Add(item);
        undo.Push(old);
        Revalidate();Changed?.Invoke();Invalidate();
    }

    public bool MoveGraphic(Guid id,double dx,double dy)
    {
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return false;
        if(Math.Abs(dx)<1e-6&&Math.Abs(dy)<1e-6)return false;
        var list=Data.Sheets[Sheet].Graphics;
        int idx=list.FindIndex(g=>g.Id==id);
        if(idx<0)return false;
        var old=CaptureState();
        list[idx]=SheetGraphicGeometry.Translate(list[idx],dx,dy);
        undo.Push(old);
        Revalidate();Changed?.Invoke();Invalidate();
        return true;
    }

    public bool RemoveGraphic(Guid id)
    {
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return false;
        var list=Data.Sheets[Sheet].Graphics;
        int idx=list.FindIndex(g=>g.Id==id);
        if(idx<0)return false;
        var old=CaptureState();
        list.RemoveAt(idx);
        undo.Push(old);
        Revalidate();Changed?.Invoke();Invalidate();
        return true;
    }

    public int ClearSheetGraphics()
    {
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return 0;
        var list=Data.Sheets[Sheet].Graphics;
        if(list.Count==0)return 0;
        var old=CaptureState();
        int n=list.Count;
        list.Clear();
        undo.Push(old);
        Revalidate();Changed?.Invoke();Invalidate();
        return n;
    }

    public int ArrayGraphic(Guid id,bool circular,int cols,int rows,
        double gapOrStepX,double gapOrStepY,bool useGap,
        double cx,double cy,int count,double totalAngleDeg)
    {
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return 0;
        var list=Data.Sheets[Sheet].Graphics;
        int idx=list.FindIndex(g=>g.Id==id);
        if(idx<0)return 0;
        var src=list[idx];
        var old=CaptureState();
        List<SheetGraphicItem> copies;
        if(circular)
        {
            copies=SheetGraphicGeometry.CreateCircularArray(src,cx,cy,count,totalAngleDeg);
        }
        else
        {
            var b=SheetGraphicGeometry.GetBounds(src);
            double sx=useGap?(b.Width+gapOrStepX):gapOrStepX;
            double sy=useGap?(b.Height+gapOrStepY):gapOrStepY;
            copies=SheetGraphicGeometry.CreateRectangularArray(src,cols,rows,sx,sy);
        }
        if(copies.Count==0)return 0;
        list.AddRange(copies);
        undo.Push(old);
        Revalidate();Changed?.Invoke();Invalidate();
        return copies.Count;
    }

    public int ArraySelectedPlacement(bool circular,int cols,int rows,
        double gapOrStepX,double gapOrStepY,bool useGap,
        double cx,double cy,int count,double totalAngleDeg,bool rotateItems)
    {
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return 0;
        if(SourceParts==null||SourceMappings==null)return 0;
        var list=Data.Sheets[Sheet].Placements;
        int targetIdx=SelectedIndex>=0&&SelectedIndex<list.Count?SelectedIndex
            :(selected.Count>0?selected.First():-1);
        if(targetIdx<0||targetIdx>=list.Count)return 0;

        var src=list[targetIdx];
        int pIdx=SourceParts.FindIndex(x=>ReferenceEquals(x,src.Part));
        if(pIdx<0)return 0;

        var copiesSpec=new List<(double X,double Y,double Rot)>();
        if(circular)
        {
            int n=Math.Clamp(count,2,180);
            bool full=Math.Abs(Math.Abs(totalAngleDeg)-360.0)<1e-4;
            double step=full?totalAngleDeg/n:totalAngleDeg/Math.Max(1,n-1);
            var sb=PlacementGeometry.PlacedCutBounds(src);
            double curCx=(sb.MinX+sb.MaxX)*0.5, curCy=(sb.MinY+sb.MaxY)*0.5;
            for(int i=1;i<n;i++)
            {
                double da=step*i;
                double rad=da*Math.PI/180.0;
                double dx=curCx-cx, dy=curCy-cy;
                double newCx=cx+dx*Math.Cos(rad)-dy*Math.Sin(rad);
                double newCy=cy+dx*Math.Sin(rad)+dy*Math.Cos(rad);
                double newRot=rotateItems?src.RotationDegrees+da:src.RotationDegrees;
                var zeroPl=src with{OriginX=0,OriginY=0,RotationDegrees=newRot};
                var zb=PlacementGeometry.PlacedCutBounds(zeroPl);
                double ox=newCx-(zb.MinX+zb.MaxX)*0.5;
                double oy=newCy-(zb.MinY+zb.MaxY)*0.5;
                copiesSpec.Add((ox,oy,newRot));
            }
        }
        else
        {
            int cN=Math.Clamp(cols,1,50), rN=Math.Clamp(rows,1,50);
            var b=PlacementGeometry.PlacedCutBounds(src);
            double sx=useGap?(b.Width+gapOrStepX):gapOrStepX;
            double sy=useGap?(b.Height+gapOrStepY):gapOrStepY;
            for(int r=0;r<rN;r++)
            for(int c=0;c<cN;c++)
            {
                if(r==0&&c==0)continue;
                copiesSpec.Add((src.OriginX+c*sx,src.OriginY+r*sy,src.RotationDegrees));
            }
        }
        if(copiesSpec.Count==0)return 0;

        var old=CaptureState();
        var stamp=Session?.Stamp();
        var oldPart=SourceParts[pIdx];
        int oldQty=oldPart.Quantity;
        var updatedPart=oldPart with{Quantity=oldQty+copiesSpec.Count};
        SourceParts[pIdx]=updatedPart;
        foreach(var sh in Data.Sheets)
        {
            for(int i=0;i<sh.Placements.Count;i++)
            {
                if(ReferenceEquals(sh.Placements[i].Part,oldPart))
                    sh.Placements[i]=sh.Placements[i] with{Part=updatedPart};
            }
        }
        int startIdx=list.Count;
        PlacementCamSettings? arrayCam=src.Cam?.ContourOverrides is {Count:>0} co
            ?new PlacementCamSettings(ContourOverrides:co.ToList())
            :null;
        for(int k=0;k<copiesSpec.Count;k++)
        {
            var spec=copiesSpec[k];
            list.Add(new NestingPlacement(updatedPart,oldQty+1+k,spec.X,spec.Y,Sheet,spec.Rot,src.Mirrored){Cam=arrayCam});
        }
        undo.Push(old);
        selected.Clear();
        for(int i=startIdx;i<list.Count;i++)selected.Add(i);
        SelectedIndex=list.Count-1;
        if(Session!=null&&stamp is { } before)
            Session.RecordChange("array",AppLoc.T($"Массив: +{copiesSpec.Count} экз. «{updatedPart.Name}»", $"Array: +{copiesSpec.Count} pcs \"{updatedPart.Name}\""),
                list.Skip(startIdx).Select(p=>p.Id),before);
        Revalidate();Changed?.Invoke();Invalidate();
        return copiesSpec.Count;
    }

    public void Undo()
    {
        if(ReviewMode||Data==null||dragging||boxing||undo.Count==0)return;
        var stamp=Session?.Stamp();
        Restore(undo.Pop());
        if(Session!=null&&stamp is { } before)
            Session.RecordChange("undo",AppLoc.T("Отмена последнего действия", "Undo last action"),
                Array.Empty<Guid>(),before);
        Notify?.Invoke(AppLoc.T("Последнее действие отменено.", "Last action undone."));
    }
    private (double scale,double x,double y) Projection()
    {
        if(Data==null)return(0,0,0);
        var o=Data.OptionsFor(Sheet);
        double sc=Math.Min((Width-56)/o.SheetWidthMm,(Height-70)/o.SheetHeightMm);
        return(sc*zoom,(Width-o.SheetWidthMm*sc)/2+panX,(Height-o.SheetHeightMm*sc)/2+panY);
    }
    private (double x,double y) ToWorld(Point px)
    {
        var (scale,x,y)=Projection();
        if(scale<=0||Data==null)return(0,0);
        return((px.X-x)/scale,Data.OptionsFor(Sheet).SheetHeightMm-(px.Y-y)/scale);
    }
    private static Bounds2D FrameBounds((double x,double y) a,(double x,double y) b)=>
        new(Math.Min(a.x,b.x),Math.Min(a.y,b.y),Math.Max(a.x,b.x),Math.Max(a.y,b.y));

    private bool HitTestPlacement(Point location,out int hit,out PartDefinition? hitPart)
    {
        hit=-1;hitPart=null;
        if(Data==null||Data.Sheets.Count==0)return false;
        var (scale,_,_)=Projection();if(scale<=0)return false;
        var (x,y)=ToWorld(location);
        int safeSheet=Math.Clamp(Sheet,0,Data.Sheets.Count-1);
        var placements=Data.Sheets[safeSheet].Placements;
        try
        {
            for(int i=placements.Count-1;i>=0;i--)
                if(LayoutSelection.Hit(placements[i],x,y,Math.Max(0.05,4/scale)))
                {
                    hit=i;hitPart=placements[i].Part;
                    return true;
                }
            return true;
        }
        catch(Exception ex){Notify?.Invoke(AppLoc.T("Ошибка выделения: ", "Selection error: ")+ex.Message);return false;}
    }

    private void ShowCanvasContextMenu(Point location,PartDefinition? hitPart)
    {
        if(Data==null)return;
        bool canEdit=!ReviewMode;
        var menu=new ContextMenuStrip();
        menu.Closed+=(_,_)=>
        {
            if(!IsDisposed)BeginInvoke(new Action(menu.Dispose));
            else menu.Dispose();
        };

        if(hitPart!=null)
        {
            string title=selected.Count==1
                ?AppLoc.T($"{hitPart.Name} ({hitPart.Bounds.Width:0.#} × {hitPart.Bounds.Height:0.#} мм)", $"{hitPart.Name} ({hitPart.Bounds.Width:0.#} × {hitPart.Bounds.Height:0.#} mm)")
                :AppLoc.T($"Выбрано деталей: {selected.Count}", $"Selected parts: {selected.Count}");
            menu.Items.Add(new ToolStripMenuItem(title){Enabled=false});

            var moveMenu=new ToolStripMenuItem(AppLoc.T("Перенести на лист", "Move to Sheet")){Enabled=canEdit&&selected.Count>0};
            for(int i=0;i<Data.Sheets.Count;i++)
            {
                if(i==Sheet)continue;
                int target=i;
                int count=Data.Sheets[i].Placements.Count;
                moveMenu.DropDownItems.Add(AppLoc.T($"Лист {target+1} ({count} дет.)", $"Sheet {target+1} ({count} pcs)"),null,
                    (_, _)=>TransferSelectionToSheet(target));
            }
            if(moveMenu.DropDownItems.Count>0)
                moveMenu.DropDownItems.Add(new ToolStripSeparator());
            moveMenu.DropDownItems.Add(AppLoc.T("+ Новый лист", "+ New Sheet"),null,(_, _)=>TransferSelectionToNewSheet());
            menu.Items.Add(moveMenu);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Повернуть на 90° ↷", "Rotate 90° CW"),null,(_, _)=>RotateSelected(-90)){Enabled=canEdit});
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Повернуть на 90° ↶", "Rotate 90° CCW"),null,(_, _)=>RotateSelected(90)){Enabled=canEdit});

            var rotateMenu=new ToolStripMenuItem(AppLoc.T("Поворот на угол", "Rotate")){Enabled=canEdit};
            rotateMenu.DropDownItems.Add("↶ +15°",null,(_, _)=>RotateSelected(15));
            rotateMenu.DropDownItems.Add("15° ↷",null,(_, _)=>RotateSelected(-15));
            rotateMenu.DropDownItems.Add("↶ +1°",null,(_, _)=>RotateSelected(1));
            rotateMenu.DropDownItems.Add("1° ↷",null,(_, _)=>RotateSelected(-1));
            rotateMenu.DropDownItems.Add("180°",null,(_, _)=>RotateSelected(180));
            if(selected.Count>1)
            {
                rotateMenu.DropDownItems.Add(new ToolStripSeparator());
                rotateMenu.DropDownItems.Add(AppLoc.T("Каждую деталь на 90° ↷", "Each Part 90° CW"),null,(_, _)=>RotateSelected(-90,true));
            }
            menu.Items.Add(rotateMenu);

            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Отразить зеркально", "Mirror"),null,(_, _)=>
            {
                if(ConfirmMirror?.Invoke()??true)
                    MirrorSelected();
            }){Enabled=canEdit});

            if(selected.Count>=2)
            {
                var alignMenu=new ToolStripMenuItem(AppLoc.T("Выровнять", "Align")){Enabled=canEdit};
                foreach(var (label,mode) in new[]
                {
                    (AppLoc.T("Левые края","Left Edges"),LayoutAlignment.Left),(AppLoc.T("Правые края","Right Edges"),LayoutAlignment.Right),
                    (AppLoc.T("Верхние края","Top Edges"),LayoutAlignment.Top),(AppLoc.T("Нижние края","Bottom Edges"),LayoutAlignment.Bottom),
                    (AppLoc.T("Центры по X","Center X"),LayoutAlignment.CenterX),(AppLoc.T("Центры по Y","Center Y"),LayoutAlignment.CenterY)
                })
                    alignMenu.DropDownItems.Add(label,null,(_, _)=>AlignSelected(mode));
                menu.Items.Add(alignMenu);
            }
            if(selected.Count>=3)
            {
                var distMenu=new ToolStripMenuItem(AppLoc.T("Интервал", "Distribute")){Enabled=canEdit};
                distMenu.DropDownItems.Add(AppLoc.T("По горизонтали", "Horizontally"),null,(_, _)=>DistributeSelected(LayoutDistribution.Horizontal));
                distMenu.DropDownItems.Add(AppLoc.T("По вертикали", "Vertically"),null,(_, _)=>DistributeSelected(LayoutDistribution.Vertical));
                menu.Items.Add(distMenu);
            }

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Копировать  (Ctrl+C)", "Copy  (Ctrl+C)"),null,(_, _)=>CopySelection()));
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Вырезать  (Ctrl+X)", "Cut  (Ctrl+X)"),null,(_, _)=>CutSelection()){Enabled=canEdit});
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Вставить  (Ctrl+V)", "Paste  (Ctrl+V)"),null,(_, _)=>PasteSelection())
                {Enabled=canEdit&&clipboard is {Length:>0}});

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Приблизить к детали", "Zoom to Part"),null,(_, _)=>FitSelection()));
            if(FocusPartInList!=null)
                menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Найти в списке деталей", "Locate in Parts List"),null,(_, _)=>FocusPartInList(hitPart)));
        }
        else
        {
            if(canEdit&&clipboard is {Length:>0})
            {
                menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Вставить  (Ctrl+V)", "Paste  (Ctrl+V)"),null,(_, _)=>PasteSelection()));
                menu.Items.Add(new ToolStripSeparator());
            }
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Выбрать все на листе  (Ctrl+A)", "Select All on Sheet  (Ctrl+A)"),null,(_, _)=>SelectAll()));
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Показать весь лист", "Fit Sheet"),null,(_, _)=>FitSheet()));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Добавить новый лист", "Add New Sheet"),null,(_, _)=>CreateSheet()){Enabled=canEdit});
        }

        if(canEdit&&undo.Count>0)
        {
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Отменить  (Ctrl+Z)", "Undo  (Ctrl+Z)"),null,(_, _)=>Undo()));
        }

        menu.Show(this,location);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(Data==null)return;
        if(e.Button==MouseButtons.Middle)
        {
            panning=true;panStart=e.Location;Capture=true;Cursor=Cursors.SizeAll;return;
        }
        if(e.Button==MouseButtons.Right)
        {
            Focus();
            if(!HitTestPlacement(e.Location,out int rHit,out var rPart))return;
            if(rHit>=0&&!selected.Contains(rHit))
            {
                selected.Clear();selected.Add(rHit);SelectedIndex=rHit;
                ReportSelection();Changed?.Invoke();Invalidate();
            }
            ShowCanvasContextMenu(e.Location,rPart);
            return;
        }
        if(e.Button!=MouseButtons.Left)return;
        Focus();dragStart=e.Location;frameEnd=e.Location;
        if(!HitTestPlacement(e.Location,out int hit,out _))return;
        bool additive=ModifierKeys.HasFlag(Keys.Control)||ModifierKeys.HasFlag(Keys.Shift);
        if(hit>=0)
        {
            if(additive)
            {
                if(!selected.Add(hit))selected.Remove(hit);
                SelectedIndex=selected.Contains(hit)?hit:(selected.Count>0?selected.Max():-1);
                ReportSelection();Changed?.Invoke();Invalidate();return;
            }
            if(!selected.Contains(hit)){selected.Clear();selected.Add(hit);}
            SelectedIndex=hit;
            dragging=true;Capture=true;
            if(ReviewMode)
            {
                Notify?.Invoke(AppLoc.T("Есть предложение ИИ — примените или отклоните его.", "AI proposal pending — apply or reject it first."));
                dragging=false;Capture=false;return;
            }
            dragOriginal=LayoutGroupCommands.Snapshot(Data,Sheet,selected);
            dragSnapshot=CaptureState();
            dragStamp=Session?.Stamp();
            ReportSelection();Changed?.Invoke();Invalidate();
        }
        else
        {
            boxing=true;addSelection=additive;Capture=true;
            if(!additive){selected.Clear();SelectedIndex=-1;}
            Changed?.Invoke();Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(panning)
        {
            panX+=e.X-panStart.X;panY+=e.Y-panStart.Y;
            panStart=e.Location;Invalidate();return;
        }
        if(boxing)
        {
            frameEnd=e.Location;Invalidate();return;
        }
        if(!dragging||dragOriginal==null||Data==null)return;
        var (scale,_,_)=Projection();if(scale<=0)return;
        double dx=(e.X-dragStart.X)/scale,dy=-(e.Y-dragStart.Y)/scale;
        var list=Data.Sheets[Sheet].Placements;
        foreach(var entry in dragOriginal)
            list[entry.Index]=entry.Before with
            {OriginX=entry.Before.OriginX+dx,OriginY=entry.Before.OriginY+dy};
        // Fast incremental drag validation: check sheet bounds + only pairs
        // involving moved placements whose AABB overlaps with neighbours.
        CurrentValid=QuickValidateDragged(Data,Sheet,selected);
        if(CurrentValid)invalidParts.Clear();
        Notify?.Invoke(CurrentValid?
            AppLoc.T($"Перенос: ΔX={dx:0.##}, ΔY={dy:0.##} мм · выделено {selected.Count}", $"Move: ΔX={dx:0.##}, ΔY={dy:0.##} mm · selected {selected.Count}"):
            AppLoc.T("Выход за границы или конфликт контуров", "Out of bounds or contour conflict"));
        Invalidate();Update();
    }

    private static bool QuickValidateDragged(NestingResult data,int sheetIndex,
        IReadOnlyCollection<int> movedIndices)
    {
        var list=data.Sheets[sheetIndex].Placements;
        var o=data.OptionsFor(sheetIndex);
        double gap=o.GapMm;
        foreach(int idx in movedIndices)
        {
            var p=list[idx];
            var b=PlacementGeometry.PlacedCutBounds(p);
            if(b.MinX<o.MarginMm-1e-6||b.MinY<o.MarginMm-1e-6||
               b.MaxX>o.SheetWidthMm-o.MarginMm+1e-6||
               b.MaxY>o.SheetHeightMm-o.MarginMm+1e-6)
                return false;
            var near=new List<NestingPlacement>();
            for(int j=0;j<list.Count;j++)
            {
                if(j==idx)continue;
                if(movedIndices.Contains(j)&&j<idx)continue;
                var bj=PlacementGeometry.PlacedCutBounds(list[j]);
                if(b.MaxX+gap<=bj.MinX||bj.MaxX+gap<=b.MinX||
                   b.MaxY+gap<=bj.MinY||bj.MaxY+gap<=b.MinY)
                    continue;
                near.Add(list[j]);
            }
            if(near.Count>0)
            {
                var temp=new NestingResult{Options=o};
                var sh=new NestingSheet{Index=0};
                sh.Placements.Add(p with{SheetIndex=0});
                foreach(var np in near)sh.Placements.Add(np with{SheetIndex=0});
                temp.Sheets.Add(sh);
                if(!LayoutSafety.Validate(temp,0,out _))
                    return false;
            }
        }
        return true;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(panning)
        {
            panX+=e.X-panStart.X;panY+=e.Y-panStart.Y;
            panning=false;Capture=false;Cursor=Cursors.Cross;Invalidate();return;
        }
        if(boxing&&Data!=null)
        {
            frameEnd=e.Location;boxing=false;Capture=false;
            int dx=frameEnd.X-dragStart.X,dy=frameEnd.Y-dragStart.Y;
            if(Math.Abs(dx)>3||Math.Abs(dy)>3)
            {
                bool full=dx>=0;
                var region=FrameBounds(ToWorld(dragStart),ToWorld(frameEnd));
                var list=Data.Sheets[Sheet].Placements;
                try
                {
                    for(int i=0;i<list.Count;i++)
                    {
                        bool found=full?LayoutSelection.Window(list[i],region):
                            LayoutSelection.Crosses(list[i],region);
                        if(found)selected.Add(i);
                    }
                    if(selected.Count>0)SelectedIndex=selected.Max();
                    Notify?.Invoke((full?AppLoc.T("Оконное","Window"):AppLoc.T("Секущее","Crossing"))+AppLoc.T(" выделение: "," selection: ")+selected.Count+AppLoc.T(" деталей."," part(s)."));
                }
                catch(Exception ex){Notify?.Invoke(AppLoc.T("Ошибка рамочного выделения: ","Box selection error: ")+ex.Message);}
            }
            else if(!addSelection){selected.Clear();SelectedIndex=-1;ReportSelection();}
            Changed?.Invoke();Invalidate();return;
        }
        if(dragging&&Data!=null&&dragOriginal!=null)
        {
            Capture=false;dragging=false;
            if(dragOriginal.Any(p=>!Equals(Data.Sheets[Sheet].Placements[p.Index],p.Before)))
            {
                if(dragSnapshot!=null)undo.Push(dragSnapshot);
                if(Session!=null&&dragStamp is { } before)
                    Session.RecordChange("drag",AppLoc.T($"Перенос {selected.Count} дет.",$"Moved {selected.Count} part(s)"),
                        selected.Order().Select(i=>Data.Sheets[Sheet].Placements[i].Id),before);
                Revalidate();
                Notify?.Invoke(CurrentValid?
                    AppLoc.T($"Перемещено деталей: {dragOriginal.Count}. Ctrl+Z — отмена.",$"Moved {dragOriginal.Count} part(s). Ctrl+Z to undo."):
                    AppLoc.T("Черновое пересечение оставлено: исправьте его до экспорта DXF.","Draft overlap kept: fix before DXF export."));
            }
            dragOriginal=null;dragSnapshot=null;dragStamp=null;Revalidate();Changed?.Invoke();Invalidate();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if(Data!=null&&ModifierKeys.HasFlag(Keys.Control))
        {
            var (oldScale,ox,oy)=Projection();
            if(oldScale<=0)return;
            double worldX=(e.X-ox)/oldScale,worldY=(e.Y-oy)/oldScale;
            zoom=Math.Clamp(zoom*(e.Delta>0?1.2:1/1.2),0.4,25);
            var (newScale,newX,newY)=Projection();
            panX+=e.X-(newX+worldX*newScale);
            panY+=e.Y-(newY+worldY*newScale);
            Invalidate();return;
        }
        RotateSelected(e.Delta>0?(ModifierKeys.HasFlag(Keys.Shift)?1:15):
            (ModifierKeys.HasFlag(Keys.Shift)?-1:-15));
    }
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if(e.Button==MouseButtons.Left && !dragging && !boxing)FitSheet();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;g.Clear(Color.White);
        if(Data==null)
        {
            TextRenderer.DrawText(g,AppLoc.T("Добавьте DXF и выполните раскладку","Add DXF parts and run nesting"),
                new Font("Segoe UI",13),ClientRectangle,Color.Gray,
                TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
            return;
        }
        var o=Data.OptionsFor(Sheet);
        var (scale,x0,y0)=Projection();if(scale<=0)return;
        PointF Point(double x,double y)=>new((float)(x0+x*scale),
            (float)(y0+(o.SheetHeightMm-y)*scale));
        var sheet=new RectangleF((float)x0,(float)y0,
            (float)(o.SheetWidthMm*scale),(float)(o.SheetHeightMm*scale));
        using var bg=new SolidBrush(Color.FromArgb(237,242,245));
        g.FillRectangle(bg,sheet);g.DrawRectangle(Pens.DarkSlateGray,
            sheet.X,sheet.Y,sheet.Width,sheet.Height);
        if(Data.Sheets.Count==0)return;
        int safeSheet=Math.Clamp(Sheet,0,Data.Sheets.Count-1);
        var placements=Data.Sheets[safeSheet].Placements;
        using var normalPen=new Pen(Color.FromArgb(30,87,120),1.35f);
        using var selectedPen=new Pen(Color.FromArgb(122,55,201),2.2f);
        using var draggingPen=new Pen(Color.FromArgb(220,41,50),2.7f);
        using var conflictPen=new Pen(Color.FromArgb(238,137,21),2.45f);
        using var engravePen=new Pen(Color.FromArgb(172,68,129),1.2f);
        var partBrushes=new Dictionary<PartDefinition,SolidBrush>(ReferenceEqualityComparer.Instance);
        try
        {
        for(int i=0;i<placements.Count;i++)
        {
            var placement=placements[i];
            var b=PlacementGeometry.PlacedCutBounds(placement);
            var rect=RectangleF.FromLTRB((float)(x0+b.MinX*scale),
                (float)(y0+(o.SheetHeightMm-b.MaxY)*scale),
                (float)(x0+b.MaxX*scale),
                (float)(y0+(o.SheetHeightMm-b.MinY)*scale));
            bool chosen=selected.Contains(i);
            bool activeDrag=dragging&&chosen;
            bool problem=invalidParts.Contains(i);
            if(ColorByPart)
            {
                if(!partBrushes.TryGetValue(placement.Part,out var brush))
                {
                    int idx=SourceParts!=null?SourceParts.IndexOf(placement.Part):-1;
                    if(idx<0)idx=Math.Abs(placement.Part.Name.GetHashCode());
                    brush=new SolidBrush(Color.FromArgb(72,PartPalette.ColorForIndex(idx)));
                    partBrushes[placement.Part]=brush;
                }
                var key=(placement.Part,(long)Math.Round(placement.RotationDegrees*100),placement.Mirrored);
                if(!fillShapeCache.TryGetValue(key,out var shape))
                {
                    try{shape=NestingPolygonGeometry.Build(placement.Part,placement.RotationDegrees,placement.Mirrored);}
                    catch{shape=null;}
                    if(fillShapeCache.Count>=MaxFillShapeCacheEntries)fillShapeCache.Clear();
                    fillShapeCache[key]=shape;
                }
                if(shape!=null && shape.Paths.Count>0)
                {
                    using var gp=new GraphicsPath(FillMode.Alternate);
                    foreach(var poly in shape.Paths)
                    {
                        if(poly.Count<3)continue;
                        var pts=new PointF[poly.Count];
                        for(int k=0;k<poly.Count;k++)
                        {
                            double wx=poly[k].X/NestingPolygonGeometry.Scale+placement.OriginX;
                            double wy=poly[k].Y/NestingPolygonGeometry.Scale+placement.OriginY;
                            pts[k]=Point(wx,wy);
                        }
                        gp.AddPolygon(pts);
                    }
                    g.FillPath(brush,gp);
                }
            }
            // Color priority: actively dragged CUT contour = red;
            // any unresolved conflict or boundary violation = orange,
            // even if the user clicked empty space and deselected everything.
            // There is deliberately NO semi-transparent fill or bounding box.
            foreach(var edge in PlacementGeometry.OnSheet(placement)
                .Where(x=>x.Layer is "CUT" or "ENGRAVE"))
            {
                var pen=edge.Layer=="ENGRAVE"?engravePen:
                    activeDrag?draggingPen:
                    problem?conflictPen:
                    chosen?selectedPen:normalPen;                if(edge.Kind==ElementKind.Line)
                {
                    g.DrawLine(pen,Point(edge.X,edge.Y),Point(edge.X2,edge.Y2));
                    continue;
                }
                int n=edge.Kind==ElementKind.Circle?96:
                    Math.Max(3,(int)Math.Ceiling(Math.Abs(edge.SweepDegrees)/3));
                double start=edge.Kind==ElementKind.Circle?0:edge.StartDegrees,
                       sweep=edge.Kind==ElementKind.Circle?360:edge.SweepDegrees;
                var points=Enumerable.Range(0,n+1).Select(k=>
                {
                    double a=(start+sweep*k/n)*Math.PI/180;
                    return Point(edge.X+edge.Radius*Math.Cos(a),
                        edge.Y+edge.Radius*Math.Sin(a));
                }).ToArray();
                g.DrawLines(pen,points);
            }
            if(chosen)
            {
                string label=placement.Part.Name+" · "+placement.RotationDegrees.ToString("0.#")+"°";
                TextRenderer.DrawText(g,label,Font,
                    new Rectangle((int)rect.Left,(int)Math.Max(27,rect.Top-23),
                        Math.Max(90,(int)rect.Width),23),
                    activeDrag?Color.Firebrick:problem?Color.DarkOrange:Color.FromArgb(80,42,145),
                    TextFormatFlags.EndEllipsis|TextFormatFlags.SingleLine);
            }
        }
        }
        finally
        {
            foreach(var b in partBrushes.Values)b.Dispose();
        }
        if(boxing)
        {
            bool window=frameEnd.X>=dragStart.X;
            using var boxPen=new Pen(window?Color.FromArgb(0,96,188):
                Color.FromArgb(16,144,92),1.5f)
                {DashStyle=window?DashStyle.Solid:DashStyle.Dash};
            using var boxFill=new SolidBrush(window?
                Color.FromArgb(32,15,100,209):Color.FromArgb(32,20,156,94));
            var rectangle=Rectangle.FromLTRB(Math.Min(dragStart.X,frameEnd.X),
                Math.Min(dragStart.Y,frameEnd.Y),Math.Max(dragStart.X,frameEnd.X),
                Math.Max(dragStart.Y,frameEnd.Y));
            g.FillRectangle(boxFill,rectangle);g.DrawRectangle(boxPen,rectangle);
        }
        string header=AppLoc.T(
            $"Лист {Sheet+1}/{Data.Sheets.Count} · {o.SheetWidthMm:0} × {o.SheetHeightMm:0} мм · зазор {o.GapMm:0.#} мм · выбрано: {selected.Count}",
            $"Sheet {Sheet+1}/{Data.Sheets.Count} · {o.SheetWidthMm:0} × {o.SheetHeightMm:0} mm · gap {o.GapMm:0.#} mm · selected: {selected.Count}");
        if(!CurrentValid)header+=AppLoc.T("  |  ЧЕРНОВИК: ошибки, экспорт DXF запрещён","  |  DRAFT: errors present, DXF export disabled");
        TextRenderer.DrawText(g,header,Font,
            new Rectangle(7,5,Math.Max(1,Width-12),25),
            CurrentValid?Color.FromArgb(48,72,87):Color.Firebrick,TextFormatFlags.EndEllipsis);
    }

    public bool PlacePartFromList(int partIndex,double worldX,double worldY,bool centerAtPoint,out bool qtyIncremented)
    {
        qtyIncremented=false;
        if(ReviewMode||Data==null||SourceParts==null||Sheet<0||Sheet>=Data.Sheets.Count)return false;
        if(partIndex<0||partIndex>=SourceParts.Count)return false;

        var old=CaptureState();
        var stamp=Session?.Stamp();
        var part=SourceParts[partIndex];
        int placedCount=Data.Sheets.Sum(s=>s.Placements.Count(p=>ReferenceEquals(p.Part,part)));
        if(placedCount>=part.Quantity)
        {
            qtyIncremented=true;
            var updated=part with{Quantity=part.Quantity+1};
            SourceParts[partIndex]=updated;
            foreach(var sh in Data.Sheets)
                for(int i=0;i<sh.Placements.Count;i++)
                    if(ReferenceEquals(sh.Placements[i].Part,part))
                        sh.Placements[i]=sh.Placements[i] with{Part=updated};
            part=updated;
        }

        var usedInstances=Data.Sheets
            .SelectMany(s=>s.Placements)
            .Where(p=>ReferenceEquals(p.Part,part))
            .Select(p=>p.Instance)
            .ToHashSet();
        int nextInst=1;
        while(usedInstances.Contains(nextInst))nextInst++;

        double ox=centerAtPoint?worldX-part.Bounds.Width*0.5:worldX;
        double oy=centerAtPoint?worldY-part.Bounds.Height*0.5:worldY;
        var list=Data.Sheets[Sheet].Placements;
        var placed=new NestingPlacement(part,nextInst,ox,oy,Sheet);
        list.Add(placed);
        undo.Push(old);

        selected.Clear();
        selected.Add(list.Count-1);
        SelectedIndex=list.Count-1;

        if(Session!=null&&stamp is { } before)
            Session.RecordChange("place-part",AppLoc.T($"Размещена деталь «{part.Name}» (экз. {nextInst})",$"Placed part \"{part.Name}\" (inst. {nextInst})"),new[]{placed.Id},before);

        Revalidate();Changed?.Invoke();Invalidate();
        return true;
    }

    public int ExplodeGraphic(Guid id)
    {
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return 0;
        var list=Data.Sheets[Sheet].Graphics;
        int idx=list.FindIndex(g=>g.Id==id);
        if(idx<0)return 0;
        if(!CadGeometryOps.TryExplodeGraphic(list[idx],out var exploded))return 0;

        var old=CaptureState();
        list.RemoveAt(idx);
        list.InsertRange(idx,exploded);
        undo.Push(old);
        Revalidate();Changed?.Invoke();Invalidate();
        return exploded.Count;
    }

    public int ExplodeSelectedPlacement()
    {
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return 0;
        var placements=Data.Sheets[Sheet].Placements;
        int targetIdx=SelectedIndex>=0&&SelectedIndex<placements.Count?SelectedIndex
            :(selected.Count>0?selected.First():-1);
        if(targetIdx<0||targetIdx>=placements.Count)return 0;

        var pl=placements[targetIdx];
        var graphics=new List<SheetGraphicItem>();
        foreach(var e in PlacementGeometry.OnSheet(pl))
        {
            var g=CadGeometryOps.FromDxfToGraphic(e);
            if(g!=null)graphics.Add(g);
        }
        if(graphics.Count==0)return 0;

        var old=CaptureState();
        var stamp=Session?.Stamp();
        Data.Sheets[Sheet].Graphics.AddRange(graphics);
        placements.RemoveAt(targetIdx);
        selected.Clear();SelectedIndex=-1;
        undo.Push(old);
        if(Session!=null&&stamp is { } before)
            Session.RecordChange("explode-part",AppLoc.T($"Деталь «{pl.Part.Name}» разбита в графику ({graphics.Count} прим.)",$"Part \"{pl.Part.Name}\" exploded to sheet graphics ({graphics.Count} entities)"),new[]{pl.Id},before);
        Revalidate();Changed?.Invoke();Invalidate();
        return graphics.Count;
    }

    public bool ScaleGraphic(Guid id,double scaleX,double scaleY,double? baseX=null,double? baseY=null)
    {
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return false;
        var list=Data.Sheets[Sheet].Graphics;
        int idx=list.FindIndex(g=>g.Id==id);
        if(idx<0)return false;
        var src=list[idx];
        var b=SheetGraphicGeometry.GetBounds(src);
        double cx=baseX??(b.MinX+b.MaxX)*0.5;
        double cy=baseY??(b.MinY+b.MaxY)*0.5;
        var scaled=CadGeometryOps.ScaleGraphic(src,cx,cy,scaleX,scaleY,preserveId:true);
        if(scaled.Count==0)return false;

        var old=CaptureState();
        list.RemoveAt(idx);
        list.InsertRange(idx,scaled);
        undo.Push(old);
        Revalidate();Changed?.Invoke();Invalidate();
        return true;
    }

    public bool ScaleSelectedPlacement(double scaleX,double scaleY,out string message,double? baseX=null,double? baseY=null)
    {
        message="";
        if(ReviewMode||Data==null||SourceParts==null||SourceMappings==null||Sheet<0||Sheet>=Data.Sheets.Count)
        {
            message=AppLoc.T("Нет доступной раскладки для масштабирования.","No active layout available for scaling.");
            return false;
        }
        var placements=Data.Sheets[Sheet].Placements;
        int targetIdx=SelectedIndex>=0&&SelectedIndex<placements.Count?SelectedIndex
            :(selected.Count>0?selected.First():-1);
        if(targetIdx<0||targetIdx>=placements.Count)
        {
            message=AppLoc.T("Выберите деталь на листе.","Select a part on the sheet.");
            return false;
        }

        var pl=placements[targetIdx];
        var pb=PlacementGeometry.PlacedCutBounds(pl);
        double wx=baseX??(pb.MinX+pb.MaxX)*0.5;
        double wy=baseY??(pb.MinY+pb.MaxY)*0.5;

        List<DxfElement> localElements;
        if(Math.Abs(scaleX-scaleY)<1e-6)
        {
            var localCenter=CadGeometryOps.WorldToPlacementLocal(new DxfElement(ElementKind.Circle,"CUT",wx,wy),pl);
            localElements=CadGeometryOps.ScaleDrawing(pl.Part.Geometry,localCenter.X,localCenter.Y,scaleX,scaleY).Elements;
        }
        else
        {
            var worldDrawing=new DxfDrawing();
            worldDrawing.Elements.AddRange(PlacementGeometry.OnSheet(pl));
            var scaledWorld=CadGeometryOps.ScaleDrawing(worldDrawing,wx,wy,scaleX,scaleY);
            localElements=scaledWorld.Elements.Select(e=>CadGeometryOps.WorldToPlacementLocal(e,pl)).ToList();
        }

        return ApplyEditedPlacementElements(targetIdx,localElements,"scale-part",
            AppLoc.T($"Масштабирование детали «{pl.Part.Name}» ({scaleX:0.###}×{scaleY:0.###})",$"Scaled part \"{pl.Part.Name}\" ({scaleX:0.###}×{scaleY:0.###})"),out message);
    }

    public bool TrimAt(double worldX,double worldY,double tolMm,out string message,out Guid? branchedPartGraphicCheck,
        CadGeometryOps.SceneTarget? explicitTarget=null)
    {
        branchedPartGraphicCheck=null;
        message="";
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)
        {
            message=AppLoc.T("Редактирование сейчас недоступно.","Editing is currently unavailable.");
            return false;
        }

        var sheet=Data.Sheets[Sheet];
        var edges=CadGeometryOps.CollectSheetEdges(sheet);
        var res=CadGeometryOps.ComputeTrim(edges,worldX,worldY,tolMm,explicitTarget);
        if(!res.Found||res.TargetEdge==null)
        {
            message=res.Reason??AppLoc.T("Не найден пересечённый участок для обрезки.","No intersecting segment found to trim.");
            return false;
        }

        var target=res.TargetEdge.Target;
        if(target.IsGraphic)
        {
            var list=sheet.Graphics;
            int idx=list.FindIndex(g=>g.Id==target.GraphicId);
            if(idx<0){message=AppLoc.T("Объект графики не найден.","Graphic object not found.");return false;}
            var src=list[idx];
            var old=CaptureState();
            var replacements=new List<SheetGraphicItem>();

            if(src.Kind==GraphicShapeKind.Rectangle)
            {
                var partsEls=SheetGraphicGeometry.ToDxfElements(src);
                for(int si=0;si<partsEls.Count;si++)
                {
                    if(si==target.SubIndex)
                    {
                        foreach(var k in res.KeptSegments)
                        {
                            var kg=CadGeometryOps.FromDxfToGraphic(k,src.Layer);
                            if(kg!=null)replacements.Add(kg);
                        }
                    }
                    else
                    {
                        var sg=CadGeometryOps.FromDxfToGraphic(partsEls[si],src.Layer);
                        if(sg!=null)replacements.Add(sg);
                    }
                }
            }
            else
            {
                foreach(var k in res.KeptSegments)
                {
                    var kg=CadGeometryOps.FromDxfToGraphic(k,src.Layer);
                    if(kg!=null)replacements.Add(kg);
                }
            }

            list.RemoveAt(idx);
            list.InsertRange(idx,replacements);
            if(replacements.Count>0)branchedPartGraphicCheck=replacements[0].Id;
            undo.Push(old);
            Revalidate();Changed?.Invoke();Invalidate();
            message=AppLoc.T("Участок обрезан.","Segment trimmed.");
            return true;
        }

        if(target.PlacementIndex<0||target.PlacementIndex>=sheet.Placements.Count)
        {
            message=AppLoc.T("Деталь не найдена.","Part not found.");
            return false;
        }

        var pl=sheet.Placements[target.PlacementIndex];
        var localElems=new List<DxfElement>();
        var origElems=pl.Part.Geometry.Elements;
        for(int ei=0;ei<origElems.Count;ei++)
        {
            if(ei==target.ElementIndex)
            {
                foreach(var k in res.KeptSegments)
                    localElems.Add(CadGeometryOps.WorldToPlacementLocal(k,pl));
            }
            else
            {
                localElems.Add(origElems[ei]);
            }
        }

        return ApplyEditedPlacementElements(target.PlacementIndex,localElems,"trim-part",
            AppLoc.T($"Обрезка контура детали «{pl.Part.Name}»",$"Trimmed contour of \"{pl.Part.Name}\""),out message);
    }

    public bool ExtendAt(double worldX,double worldY,double tolMm,out string message,
        CadGeometryOps.SceneTarget? explicitTarget=null)
    {
        message="";
        if(ReviewMode||Data==null||Sheet<0||Sheet>=Data.Sheets.Count)
        {
            message=AppLoc.T("Редактирование сейчас недоступно.","Editing is currently unavailable.");
            return false;
        }

        var sheet=Data.Sheets[Sheet];
        var edges=CadGeometryOps.CollectSheetEdges(sheet);
        var res=CadGeometryOps.ComputeExtend(edges,worldX,worldY,tolMm,explicitTarget);
        if(!res.Found||res.TargetEdge==null||res.ExtendedElement==null)
        {
            message=res.Reason??AppLoc.T("Не найдена целевая линия для удлинения.","No target boundary found to extend to.");
            return false;
        }

        var target=res.TargetEdge.Target;
        if(target.IsGraphic)
        {
            var list=sheet.Graphics;
            int idx=list.FindIndex(g=>g.Id==target.GraphicId);
            if(idx<0){message=AppLoc.T("Объект графики не найден.","Graphic object not found.");return false;}
            var src=list[idx];
            var old=CaptureState();
            var replacement=CadGeometryOps.FromDxfToGraphic(res.ExtendedElement,src.Layer);
            if(replacement==null){message=AppLoc.T("Не удалось обновить примитив.","Failed to update entity.");return false;}
            if(src.Kind==GraphicShapeKind.Rectangle)
            {
                var els=SheetGraphicGeometry.ToDxfElements(src);
                var next=new List<SheetGraphicItem>();
                for(int si=0;si<els.Count;si++)
                {
                    if(si==target.SubIndex)next.Add(replacement);
                    else
                    {
                        var sg=CadGeometryOps.FromDxfToGraphic(els[si],src.Layer);
                        if(sg!=null)next.Add(sg);
                    }
                }
                list.RemoveAt(idx);
                list.InsertRange(idx,next);
            }
            else
            {
                list[idx]=replacement with{Id=src.Id};
            }
            undo.Push(old);
            Revalidate();Changed?.Invoke();Invalidate();
            message=AppLoc.T("Отрезок удлинён до границы.","Segment extended to boundary.");
            return true;
        }

        if(target.PlacementIndex<0||target.PlacementIndex>=sheet.Placements.Count)
        {
            message=AppLoc.T("Деталь не найдена.","Part not found.");
            return false;
        }

        var pl=sheet.Placements[target.PlacementIndex];
        var localElems=pl.Part.Geometry.Elements.ToList();
        if(target.ElementIndex<0||target.ElementIndex>=localElems.Count)
        {
            message=AppLoc.T("Элемент контура не найден.","Contour element not found.");
            return false;
        }
        localElems[target.ElementIndex]=CadGeometryOps.WorldToPlacementLocal(res.ExtendedElement,pl);
        return ApplyEditedPlacementElements(target.PlacementIndex,localElems,"extend-part",
            AppLoc.T($"Удлинение контура детали «{pl.Part.Name}»",$"Extended contour of \"{pl.Part.Name}\""),out message);
    }

    public bool SplitPlacementByLineAt(double worldX,double worldY,double tolMm,out string message,Guid? explicitGraphicId=null)
    {
        message="";
        if(ReviewMode||Data==null||SourceParts==null||SourceMappings==null||Sheet<0||Sheet>=Data.Sheets.Count)
        {
            message=AppLoc.T("Редактирование сейчас недоступно.","Editing is currently unavailable.");
            return false;
        }

        var sheet=Data.Sheets[Sheet];
        var lineEdges=CadGeometryOps.CollectSheetEdges(sheet)
            .Where(e=>e.Target.IsGraphic && e.Kind==ElementKind.Line &&
                      (explicitGraphicId==null || e.Target.GraphicId==explicitGraphicId.Value))
            .ToList();
        var pickedLine=CadGeometryOps.FindClosestEdge(lineEdges,worldX,worldY,tolMm);
        if(pickedLine==null)
        {
            message=AppLoc.T("Наведите на нарисованную линию реза, пересекающую деталь.","Hover over a drawn cutting line crossing the part.");
            return false;
        }

        double lMinX=Math.Min(pickedLine.X1,pickedLine.X2)-0.5;
        double lMaxX=Math.Max(pickedLine.X1,pickedLine.X2)+0.5;
        double lMinY=Math.Min(pickedLine.Y1,pickedLine.Y2)-0.5;
        double lMaxY=Math.Max(pickedLine.Y1,pickedLine.Y2)+0.5;
        var cutWorldElem=new DxfElement(ElementKind.Line,"CUT",pickedLine.X1,pickedLine.Y1,pickedLine.X2,pickedLine.Y2);

        var splitPlan=new List<(int PlacementIdx,List<List<DxfElement>> Islands)>();
        for(int pi=0;pi<sheet.Placements.Count;pi++)
        {
            var pl=sheet.Placements[pi];
            var pb=PlacementGeometry.PlacedCutBounds(pl);
            if(pb.MaxX<lMinX||pb.MinX>lMaxX||pb.MaxY<lMinY||pb.MinY>lMaxY)continue;
            var localLine=CadGeometryOps.WorldToPlacementLocal(cutWorldElem,pl);
            var islands=CadGeometryOps.SplitElementsByLine(pl.Part.Geometry.Elements,localLine.X,localLine.Y,localLine.X2,localLine.Y2);
            if(islands.Count>=2)
                splitPlan.Add((pi,islands));
        }

        if(splitPlan.Count==0)
        {
            message=AppLoc.T("Линия не пересекает замкнутый контур детали насквозь.","The line does not cut through any closed part contour.");
            return false;
        }

        var old=CaptureState();
        var stamp=Session?.Stamp();
        var affectedIds=new List<Guid>();
        var newSelectedIndices=new List<int>();
        int totalPartsCreated=0;

        double cdx=cutWorldElem.X2-cutWorldElem.X;
        double cdy=cutWorldElem.Y2-cutWorldElem.Y;
        double clen=Math.Sqrt(cdx*cdx+cdy*cdy);
        double nx=clen>1e-6?-cdy/clen:1.0;
        double ny=clen>1e-6?cdx/clen:0.0;
        var sheetOpt=Data.OptionsFor(sheet);
        double halfGap=Math.Max(2.0,sheetOpt.GapMm)*0.5;
        double sheetMargin=sheetOpt.MarginMm;

        // Apply from highest index down so removing/appending keeps earlier indices valid
        for(int k=splitPlan.Count-1;k>=0;k--)
        {
            var (pi,islands)=splitPlan[k];
            if(!ApplyMultiIslandSplitNoUndo(pi,islands,out var createdIndices,out var err))
            {
                Restore(old);
                message=err;
                return false;
            }
            totalPartsCreated+=islands.Count;
            foreach(int idx in createdIndices)
            {
                var cpl=sheet.Placements[idx];
                var cpb=PlacementGeometry.PlacedCutBounds(cpl);
                double cx=(cpb.MinX+cpb.MaxX)*0.5;
                double cy=(cpb.MinY+cpb.MaxY)*0.5;
                double side=(cx-cutWorldElem.X)*nx+(cy-cutWorldElem.Y)*ny;
                if(Math.Abs(side)>1e-4)
                {
                    double sign=side>0?1.0:-1.0;
                    double loX=sheetMargin-cpb.MinX,hiX=sheetOpt.SheetWidthMm-sheetMargin-cpb.MaxX;
                    double loY=sheetMargin-cpb.MinY,hiY=sheetOpt.SheetHeightMm-sheetMargin-cpb.MaxY;
                    double oxShift=loX<=hiX?Math.Clamp(sign*halfGap*nx,loX,hiX):0;
                    double oyShift=loY<=hiY?Math.Clamp(sign*halfGap*ny,loY,hiY):0;
                    sheet.Placements[idx]=cpl with{OriginX=cpl.OriginX+oxShift,OriginY=cpl.OriginY+oyShift};
                }
                newSelectedIndices.Add(idx);
                affectedIds.Add(sheet.Placements[idx].Id);
            }
        }

        undo.Push(old);
        selected.Clear();
        if(newSelectedIndices.Count>0)
        {
            selected.Add(newSelectedIndices[0]);
            SelectedIndex=newSelectedIndices[0];
        }
        else
        {
            SelectedIndex=-1;
        }

        if(Session!=null&&stamp is { } before)
            Session.RecordChange("split-part",AppLoc.T($"Разделение по линии: создано деталей {totalPartsCreated}",$"Split by line: created {totalPartsCreated} part(s)"),affectedIds,before);

        Revalidate();Changed?.Invoke();Invalidate();
        message=AppLoc.T($"Создано новых деталей: {totalPartsCreated} (линия осталась на листе — удалите при необходимости).",$"Created {totalPartsCreated} new part(s) (splitting line remains on sheet — delete if no longer needed).");
        return true;
    }

    private bool ApplyEditedPlacementElements(
        int placementIndex,
        IReadOnlyList<DxfElement> editedLocalElements,
        string journalKind,
        string journalDescription,
        out string message)
    {
        message="";
        if(Data==null||SourceParts==null||SourceMappings==null||Sheet<0||Sheet>=Data.Sheets.Count)
        {
            message=AppLoc.T("Список деталей недоступен.","Parts list is unavailable.");
            return false;
        }
        var sheet=Data.Sheets[Sheet];
        if(placementIndex<0||placementIndex>=sheet.Placements.Count)
        {
            message=AppLoc.T("Размещение не найдено.","Placement not found.");
            return false;
        }

        var islands=CadGeometryOps.SplitDisconnectedIslands(editedLocalElements);
        if(islands.Count>=2)
        {
            var oldMulti=CaptureState();
            var stampMulti=Session?.Stamp();
            var origId=sheet.Placements[placementIndex].Id;
            if(!ApplyMultiIslandSplitNoUndo(placementIndex,islands,out var createdIndices,out message))
            {
                Restore(oldMulti);
                return false;
            }
            undo.Push(oldMulti);
            selected.Clear();
            if(createdIndices.Count>0)
            {
                selected.Add(createdIndices[0]);
                SelectedIndex=createdIndices[0];
            }
            else
            {
                SelectedIndex=-1;
            }
            if(Session!=null&&stampMulti is { } beforeMulti)
                Session.RecordChange(journalKind,AppLoc.T($"{journalDescription} (разделено на {islands.Count} дет.)", $"{journalDescription} (split into {islands.Count} parts)"),
                    createdIndices.Select(i=>sheet.Placements[i].Id).Prepend(origId).Distinct().ToArray(),beforeMulti);
            Revalidate();Changed?.Invoke();Invalidate();
            message=AppLoc.T($"Контур разделился: получено новых деталей — {islands.Count}.", $"Contour split into {islands.Count} new part(s).");
            return true;
        }

        var pl=sheet.Placements[placementIndex];
        int partIdx=SourceParts.FindIndex(x=>ReferenceEquals(x,pl.Part));
        if(partIdx<0)
        {
            message=AppLoc.T("Исходная деталь не найдена в списке.","Source part not found in parts list.");
            return false;
        }

        var origPart=SourceParts[partIdx];
        int totalPlacementsForPart=Data.Sheets.Sum(s=>s.Placements.Count(p=>ReferenceEquals(p.Part,origPart)));
        bool branchNew=origPart.Quantity>1||totalPlacementsForPart>1;

        PartDefinition editedPart;
        double newOx,newOy;
        try
        {
            string nextName=branchNew?NextBranchedPartName(origPart.Name,SourceParts):origPart.Name;
            (editedPart,newOx,newOy)=CadGeometryOps.NormalizeEditedPart(origPart,pl,editedLocalElements,nextName,1);
        }
        catch(Exception ex)
        {
            message=ex.Message;
            return false;
        }

        var old=CaptureState();
        var stamp=Session?.Stamp();

        if(branchNew)
        {
            var decremented=origPart with{Quantity=Math.Max(1,origPart.Quantity-1)};
            SourceParts[partIdx]=decremented;
            foreach(var sh in Data.Sheets)
                for(int i=0;i<sh.Placements.Count;i++)
                    if(!(sh.Index==Sheet&&i==placementIndex)&&ReferenceEquals(sh.Placements[i].Part,origPart))
                        sh.Placements[i]=sh.Placements[i] with{Part=decremented};

            SourceParts.Add(editedPart);
            var mapCopy=new Dictionary<string,LayerOperation>(SourceMappings[partIdx],StringComparer.OrdinalIgnoreCase);
            if(editedPart.Geometry.Elements.Any(e=>e.Layer=="CUT"))mapCopy["CUT"]=LayerOperation.Cut;
            if(editedPart.Geometry.Elements.Any(e=>e.Layer=="ENGRAVE"))mapCopy["ENGRAVE"]=LayerOperation.Engrave;
            SourceMappings.Add(mapCopy);
            sheet.Placements[placementIndex]=pl with{Part=editedPart,Instance=1,OriginX=newOx,OriginY=newOy};
            message=AppLoc.T($"Контур изменён и ответвлён в отдельную деталь «{editedPart.Name}».", $"Contour modified and branched to \"{editedPart.Name}\".");
        }
        else
        {
            SourceParts[partIdx]=editedPart;
            sheet.Placements[placementIndex]=pl with{Part=editedPart,Instance=1,OriginX=newOx,OriginY=newOy};
            message=AppLoc.T($"Контур детали «{editedPart.Name}» обновлён.", $"Contour of \"{editedPart.Name}\" updated.");
        }

        undo.Push(old);
        selected.Clear();
        selected.Add(placementIndex);
        SelectedIndex=placementIndex;

        if(Session!=null&&stamp is { } before)
            Session.RecordChange(journalKind,journalDescription,new[]{pl.Id},before);

        Revalidate();Changed?.Invoke();Invalidate();
        return true;
    }

    private bool ApplyMultiIslandSplitNoUndo(
        int placementIndex,
        IReadOnlyList<List<DxfElement>> islands,
        out List<int> createdPlacementIndices,
        out string message)
    {
        createdPlacementIndices=new List<int>();
        message="";
        if(Data==null||SourceParts==null||SourceMappings==null||Sheet<0||Sheet>=Data.Sheets.Count)
        {
            message=AppLoc.T("Список деталей недоступен.","Parts list is unavailable.");
            return false;
        }
        var sheet=Data.Sheets[Sheet];
        var pl=sheet.Placements[placementIndex];
        int partIdx=SourceParts.FindIndex(x=>ReferenceEquals(x,pl.Part));
        if(partIdx<0)
        {
            message=AppLoc.T("Исходная деталь не найдена в списке.","Source part not found in parts list.");
            return false;
        }

        var origPart=SourceParts[partIdx];
        int totalPlacementsForPart=Data.Sheets.Sum(s=>s.Placements.Count(p=>ReferenceEquals(p.Part,origPart)));
        bool branchNew=origPart.Quantity>1||totalPlacementsForPart>1;

        var built=new List<(PartDefinition Part,double OriginX,double OriginY)>();
        var takenNames=SourceParts.ToList();
        try
        {
            for(int i=0;i<islands.Count;i++)
            {
                string name=NextBranchedPartName(origPart.Name,takenNames,AppLoc.T($"ч. {i+1}",$"pt. {i+1}"));
                var (part,ox,oy)=CadGeometryOps.NormalizeEditedPart(origPart,pl,islands[i],name,1);
                takenNames.Add(part);
                built.Add((part,ox,oy));
            }
        }
        catch(Exception ex)
        {
            message=ex.Message;
            return false;
        }

        var baseMap=SourceMappings[partIdx];
        static Dictionary<string,LayerOperation> MakeMap(Dictionary<string,LayerOperation> src,PartDefinition part)
        {
            var m=new Dictionary<string,LayerOperation>(src,StringComparer.OrdinalIgnoreCase);
            if(part.Geometry.Elements.Any(e=>e.Layer=="CUT"))m["CUT"]=LayerOperation.Cut;
            if(part.Geometry.Elements.Any(e=>e.Layer=="ENGRAVE"))m["ENGRAVE"]=LayerOperation.Engrave;
            return m;
        }

        if(branchNew)
        {
            var decremented=origPart with{Quantity=Math.Max(1,origPart.Quantity-1)};
            SourceParts[partIdx]=decremented;
            foreach(var sh in Data.Sheets)
                for(int i=0;i<sh.Placements.Count;i++)
                    if(!(sh.Index==Sheet&&i==placementIndex)&&ReferenceEquals(sh.Placements[i].Part,origPart))
                        sh.Placements[i]=sh.Placements[i] with{Part=decremented};

            SourceParts.Add(built[0].Part);
            SourceMappings.Add(MakeMap(baseMap,built[0].Part));
        }
        else
        {
            SourceParts[partIdx]=built[0].Part;
            SourceMappings[partIdx]=MakeMap(baseMap,built[0].Part);
        }

        sheet.Placements[placementIndex]=pl with{Part=built[0].Part,Instance=1,OriginX=built[0].OriginX,OriginY=built[0].OriginY};
        createdPlacementIndices.Add(placementIndex);

        for(int i=1;i<built.Count;i++)
        {
            SourceParts.Add(built[i].Part);
            SourceMappings.Add(MakeMap(baseMap,built[i].Part));
            var extraPl=new NestingPlacement(built[i].Part,1,built[i].OriginX,built[i].OriginY,Sheet,pl.RotationDegrees,pl.Mirrored);
            sheet.Placements.Add(extraPl);
            createdPlacementIndices.Add(sheet.Placements.Count-1);
        }

        return true;
    }

    private static string NextBranchedPartName(string baseName,IReadOnlyList<PartDefinition> existing,string? tag=null)
    {
        string clean=baseName.Trim();
        foreach(string marker in new[]{" (ред."," (ed."," (ч."," (pt."})
        {
            int idx=clean.IndexOf(marker,StringComparison.OrdinalIgnoreCase);
            if(idx>0)clean=clean[..idx];
        }
        string prefix=string.IsNullOrWhiteSpace(tag)?AppLoc.T("ред.","ed."):tag.Trim();
        string candidate=$"{clean} ({prefix})";
        if(!existing.Any(p=>string.Equals(p.Name,candidate,StringComparison.OrdinalIgnoreCase)))
            return candidate;
        for(int n=2;;n++)
        {
            candidate=$"{clean} ({prefix} {n})";
            if(!existing.Any(p=>string.Equals(p.Name,candidate,StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
    }

    public void ExpandSelectionToCombinedGroups()
    {
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count)return;
        ExpandSelectionToCombinedGroups(Data.Sheets[Sheet].Placements);
    }

    private void ExpandSelectionToCombinedGroups(IReadOnlyList<NestingPlacement> placements)
    {
        var gids=new HashSet<Guid>();
        foreach(int idx in selected)
        {
            if(idx>=0&&idx<placements.Count&&placements[idx].GroupId is { } g&&g!=Guid.Empty)
                gids.Add(g);
        }
        if(gids.Count==0)return;
        for(int i=0;i<placements.Count;i++)
        {
            if(placements[i].GroupId is { } g&&gids.Contains(g))
                selected.Add(i);
        }
    }

    public bool CombineSelectedPlacements(out string message)
    {
        message="";
        if(ReviewMode){message=AppLoc.T("Завершите рассмотрение предложения ИИ.","Finish reviewing the AI proposal first.");return false;}
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count){message=AppLoc.T("Нет активного листа.","No active sheet.");return false;}
        var sheet=Data.Sheets[Sheet];
        var sel=selected.Where(i=>i>=0&&i<sheet.Placements.Count).OrderBy(i=>i).ToList();
        if(sel.Count<2)
        {
            message=AppLoc.T("Выделите минимум 2 детали на листе для объединения в блок.","Select at least 2 parts on the sheet to combine into a block.");
            return false;
        }
        var old=CaptureState();
        var stamp=Session?.Stamp();
        var newGroupId=Guid.NewGuid();
        var selSet=sel.ToHashSet();
        var affectedIds=new List<Guid>(sel.Count);

        // Rebuild placements keeping combined block contiguous at the first selected position
        var rebuilt=new List<NestingPlacement>(sheet.Placements.Count);
        var newSelIndices=new List<int>(sel.Count);
        bool insertedGroup=false;
        for(int i=0;i<sheet.Placements.Count;i++)
        {
            if(selSet.Contains(i))
            {
                if(!insertedGroup)
                {
                    insertedGroup=true;
                    foreach(int si in sel)
                    {
                        var updated=sheet.Placements[si] with{GroupId=newGroupId};
                        newSelIndices.Add(rebuilt.Count);
                        rebuilt.Add(updated);
                        affectedIds.Add(updated.Id);
                    }
                }
            }
            else
            {
                rebuilt.Add(sheet.Placements[i]);
            }
        }
        sheet.Placements.Clear();
        sheet.Placements.AddRange(rebuilt);

        undo.Push(old);
        selected.Clear();
        foreach(int ni in newSelIndices)selected.Add(ni);
        SelectedIndex=newSelIndices[0];
        if(Session!=null&&stamp is { } b)
            Session.RecordChange("combine-parts",AppLoc.T($"Объединено деталей в блок: {sel.Count}", $"Combined {sel.Count} part(s) into a block"),affectedIds,b);
        Revalidate();Changed?.Invoke();Invalidate();
        message=AppLoc.T($"Детали объединены в единый блок резки ({sel.Count} шт.).", $"Parts combined into a cutting block ({sel.Count} pcs).");
        return true;
    }

    public bool UngroupSelectedPlacements(out string message)
    {
        message="";
        if(ReviewMode){message=AppLoc.T("Завершите рассмотрение предложения ИИ.","Finish reviewing the AI proposal first.");return false;}
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count){message=AppLoc.T("Нет активного листа.","No active sheet.");return false;}
        var sheet=Data.Sheets[Sheet];
        ExpandSelectionToCombinedGroups(sheet.Placements);
        var sel=selected.Where(i=>i>=0&&i<sheet.Placements.Count&&sheet.Placements[i].GroupId!=null).OrderBy(i=>i).ToList();
        if(sel.Count==0)
        {
            message=AppLoc.T("Среди выбранных деталей нет объединённых блоков.","No combined blocks in selection.");
            return false;
        }
        var old=CaptureState();
        var stamp=Session?.Stamp();
        var affectedIds=new List<Guid>(sel.Count);
        foreach(int idx in sel)
        {
            var cur=sheet.Placements[idx];
            var nextCam=cur.Cam is { } c ? c with{CoedgeGapMm=null} : null;
            sheet.Placements[idx]=cur with{GroupId=null,Cam=nextCam};
            affectedIds.Add(sheet.Placements[idx].Id);
        }
        undo.Push(old);
        if(Session!=null&&stamp is { } b)
            Session.RecordChange("ungroup-parts",AppLoc.T($"Разъединено деталей: {sel.Count}", $"Ungrouped {sel.Count} part(s)"),affectedIds,b);
        Revalidate();Changed?.Invoke();Invalidate();
        message=AppLoc.T($"Блок разъединён ({sel.Count} дет.).", $"Block ungrouped ({sel.Count} pcs).");
        return true;
    }

    /// <summary>
    /// Joins 2+ selected parts for common-edge cutting (Coedge / совмещённый рез):
    /// brings neighbouring parts together to an exact gap of 2 × outerKerfMm,
    /// binds them into one GroupId with CoedgeGapMm so LayoutSafety validates the shared-kerf gap,
    /// and LxdsSheetWriter emits the offset primary loop + open partial remainder.
    /// </summary>
    public bool CoedgeSelectedPlacements(double outerKerfMm,out string message)
    {
        message="";
        if(ReviewMode){message=AppLoc.T("Завершите рассмотрение предложения ИИ.","Finish reviewing the AI proposal first.");return false;}
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count){message=AppLoc.T("Нет активного листа.","No active sheet.");return false;}
        var sheet=Data.Sheets[Sheet];
        var sel=selected.Where(i=>i>=0&&i<sheet.Placements.Count).OrderBy(i=>i).ToList();
        if(sel.Count<2)
        {
            message=AppLoc.T("Выделите минимум 2 детали на листе для совмещённого реза краями (Coedge).","Select at least 2 parts on the sheet for common-edge cutting (Coedge).");
            return false;
        }

        double kerf=Math.Clamp(outerKerfMm,0.05,5.0);
        double coedgeGap=Math.Round(2.0*kerf,4);
        var opt=Data.OptionsFor(sheet);

        // Anchor is the active selection if it is in sel, otherwise the first selected placement
        int anchorIdx=sel.Contains(SelectedIndex)?SelectedIndex:sel[0];
        var placedList=new List<(int OrigIndex,NestingPlacement Pl,Bounds2D Bounds)>
        {
            (anchorIdx,sheet.Placements[anchorIdx],PlacementGeometry.PlacedCutBounds(sheet.Placements[anchorIdx]))
        };
        var remaining=sel.Where(i=>i!=anchorIdx).ToList();

        // Greedily attach each remaining part to the nearest already-anchored part with gap = 2 * kerf
        var movedMap=new Dictionary<int,NestingPlacement>();
        foreach(var item in placedList) movedMap[item.OrigIndex]=item.Pl;

        while(remaining.Count>0)
        {
            int bestRemPos=0;
            int bestAnchorPos=0;
            double bestDist=double.MaxValue;
            for(int r=0;r<remaining.Count;r++)
            {
                var rb=PlacementGeometry.PlacedCutBounds(sheet.Placements[remaining[r]]);
                double rcx=(rb.MinX+rb.MaxX)*0.5, rcy=(rb.MinY+rb.MaxY)*0.5;
                for(int a=0;a<placedList.Count;a++)
                {
                    var anchorB=placedList[a].Bounds;
                    double acx=(anchorB.MinX+anchorB.MaxX)*0.5, acy=(anchorB.MinY+anchorB.MaxY)*0.5;
                    double d=Math.Sqrt((rcx-acx)*(rcx-acx)+(rcy-acy)*(rcy-acy));
                    if(d<bestDist){bestDist=d;bestRemPos=r;bestAnchorPos=a;}
                }
            }

            int idx=remaining[bestRemPos];
            remaining.RemoveAt(bestRemPos);
            var origPl=sheet.Placements[idx];
            var pb=PlacementGeometry.PlacedCutBounds(origPl);
            var ab=placedList[bestAnchorPos].Bounds;

            double overlapX=Math.Min(pb.MaxX,ab.MaxX)-Math.Max(pb.MinX,ab.MinX);
            double overlapY=Math.Min(pb.MaxY,ab.MaxY)-Math.Max(pb.MinY,ab.MinY);

            double dx=0, dy=0;
            if(overlapX>=overlapY)
            {
                // Snap vertically (top/bottom edge)
                double pcy=(pb.MinY+pb.MaxY)*0.5, acy=(ab.MinY+ab.MaxY)*0.5;
                if(pcy>=acy) dy=(ab.MaxY+coedgeGap)-pb.MinY;
                else dy=(ab.MinY-coedgeGap)-pb.MaxY;
                // If no horizontal overlap at all, also align along X to create a shared edge
                if(overlapX<1.0) dx=ab.MinX-pb.MinX;
            }
            else
            {
                // Snap horizontally (left/right edge)
                double pcx=(pb.MinX+pb.MaxX)*0.5, acx=(ab.MinX+ab.MaxX)*0.5;
                if(pcx>=acx) dx=(ab.MaxX+coedgeGap)-pb.MinX;
                else dx=(ab.MinX-coedgeGap)-pb.MaxX;
                if(overlapY<1.0) dy=ab.MinY-pb.MinY;
            }

            var shifted=origPl with{OriginX=Math.Round(origPl.OriginX+dx,4),OriginY=Math.Round(origPl.OriginY+dy,4)};
            var sb=PlacementGeometry.PlacedCutBounds(shifted);
            if(sb.MinX<opt.MarginMm-1e-6||sb.MinY<opt.MarginMm-1e-6||
               sb.MaxX>opt.SheetWidthMm-opt.MarginMm+1e-6||sb.MaxY>opt.SheetHeightMm-opt.MarginMm+1e-6)
            {
                message=AppLoc.T($"Деталь «{origPl.Part.Name}» при примыкании выходит за полезную площадь листа.", $"Part \"{origPl.Part.Name}\" extends outside the usable sheet area after Coedge snap.");
                return false;
            }

            movedMap[idx]=shifted;
            placedList.Add((idx,shifted,sb));
        }

        // Verify that the resulting group actually shares at least one common edge
        var cwRings=new List<IReadOnlyList<(double X,double Y,double Bulge)>>();
        foreach(var (_,pl,_) in placedList)
        {
            var cutEls=PlacementGeometry.OnSheet(pl).Where(e=>e.Layer=="CUT").ToList();
            var chains=LaserCamEngine.BuildChains(cutEls.Where(e=>e.Kind is ElementKind.Line or ElementKind.Arc).ToList());
            var closed=chains.Where(c=>c.Closed&&c.Points.Count>=3).OrderByDescending(c=>c.Points.Count).FirstOrDefault();
            if(closed.Points is {Count:>=3})
            {
                var off=CoedgeCam.OffsetClosedCw(LaserCamEngine.EnsureClockwise(closed.Points),kerf);
                if(off!=null) cwRings.Add(off);
            }
        }
        bool hasShared=false;
        for(int k=1;k<cwRings.Count;k++)
        {
            if(CoedgeCam.SubtractSharedEdges(cwRings[k],cwRings.Take(k).ToList())!=null)
            {
                hasShared=true;break;
            }
        }
        if(!hasShared)
        {
            message=AppLoc.T("У выбранных деталей не найдено совпадающих прямых граней для совмещённого реза.","No matching straight edges found among selected parts for common-edge cutting.");
            return false;
        }

        var old=CaptureState();
        var stamp=Session?.Stamp();
        var newGroupId=Guid.NewGuid();
        var selSet=sel.ToHashSet();
        var affectedIds=new List<Guid>(sel.Count);

        var rebuilt=new List<NestingPlacement>(sheet.Placements.Count);
        var newSelIndices=new List<int>(sel.Count);
        bool insertedGroup=false;
        for(int i=0;i<sheet.Placements.Count;i++)
        {
            if(selSet.Contains(i))
            {
                if(!insertedGroup)
                {
                    insertedGroup=true;
                    foreach(int si in sel)
                    {
                        var cur=movedMap[si];
                        var nextCam=(cur.Cam??new PlacementCamSettings()) with{CoedgeGapMm=coedgeGap};
                        var updated=cur with{GroupId=newGroupId,Cam=nextCam};
                        newSelIndices.Add(rebuilt.Count);
                        rebuilt.Add(updated);
                        affectedIds.Add(updated.Id);
                    }
                }
            }
            else
            {
                rebuilt.Add(sheet.Placements[i]);
            }
        }
        sheet.Placements.Clear();
        sheet.Placements.AddRange(rebuilt);

        undo.Push(old);
        selected.Clear();
        foreach(int ni in newSelIndices)selected.Add(ni);
        SelectedIndex=newSelIndices[0];
        if(Session!=null&&stamp is { } b)
            Session.RecordChange("coedge-parts",AppLoc.T($"Совмещённый рез краями ({sel.Count} дет., зазор {coedgeGap:0.##} мм)",$"Common-edge cutting ({sel.Count} pcs, gap {coedgeGap:0.##} mm)"),affectedIds,b);
        Revalidate();Changed?.Invoke();Invalidate();
        message=AppLoc.T($"Детали объединены краями (Coedge): {sel.Count} шт., зазор {coedgeGap:0.##} мм (2 × {kerf:0.##} мм).",$"Common-edge Coedge applied: {sel.Count} pcs, gap {coedgeGap:0.##} mm (2 × {kerf:0.##} mm).");
        return true;
    }

    public bool SortSheetCutOrder(CamCutSortMode mode,out string message)
    {
        message="";
        if(ReviewMode){message=AppLoc.T("Завершите рассмотрение предложения ИИ.","Finish reviewing the AI proposal first.");return false;}
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count){message=AppLoc.T("Нет активного листа.","No active sheet.");return false;}
        var sheet=Data.Sheets[Sheet];
        if(sheet.Placements.Count<=1){message=AppLoc.T("На листе меньше двух деталей.","Fewer than 2 parts on sheet.");return false;}

        var selIds=selected.Where(i=>i>=0&&i<sheet.Placements.Count).Select(i=>sheet.Placements[i].Id).ToHashSet();
        var sorted=LaserCamEngine.SortPlacements(sheet.Placements,mode);
        bool anyOrderChanged=false;
        for(int i=0;i<sorted.Count;i++)
            if(sorted[i].Id!=sheet.Placements[i].Id){anyOrderChanged=true;break;}

        var old=CaptureState();
        var stamp=Session?.Stamp();
        if(anyOrderChanged)
        {
            sheet.Placements.Clear();
            sheet.Placements.AddRange(sorted);
            undo.Push(old);
            selected.Clear();
            for(int i=0;i<sheet.Placements.Count;i++)
                if(selIds.Contains(sheet.Placements[i].Id))selected.Add(i);
            SelectedIndex=selected.Count>0?selected.Min():-1;
            if(Session!=null&&stamp is { } b)
                Session.RecordChange("sort-cut-order",AppLoc.T($"Сортировка порядка резки ({mode})",$"Sort cut order ({mode})"),sheet.Placements.Select(p=>p.Id),b);
            Changed?.Invoke();Invalidate();
        }
        string modeTitle=mode switch
        {
            CamCutSortMode.SnakeX=>AppLoc.T("змейкой по X","Snake X"),
            CamCutSortMode.SnakeY=>AppLoc.T("змейкой по Y","Snake Y"),
            CamCutSortMode.BottomToTop=>AppLoc.T("снизу вверх","Bottom to Top"),
            _=>AppLoc.T("вложенные детали → кратчайший ход","nested first → shortest path")
        };
        message=AppLoc.T($"Порядок резки листа отсортирован ({modeTitle}, деталей: {sheet.Placements.Count}).",$"Sheet cut order sorted ({modeTitle}, {sheet.Placements.Count} parts).");
        return true;
    }

    public bool MoveSelectedInCutOrder(bool toFirst,out string message)
    {
        message="";
        if(ReviewMode){message=AppLoc.T("Завершите рассмотрение предложения ИИ.","Finish reviewing the AI proposal first.");return false;}
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count){message=AppLoc.T("Нет активного листа.","No active sheet.");return false;}
        var sheet=Data.Sheets[Sheet];
        ExpandSelectionToCombinedGroups(sheet.Placements);
        var sel=selected.Where(i=>i>=0&&i<sheet.Placements.Count).OrderBy(i=>i).ToList();
        if(sel.Count==0){message=AppLoc.T("Выберите деталь для изменения её очереди резки.","Select a part to change its cutting order.");return false;}

        var old=CaptureState();
        var stamp=Session?.Stamp();
        var selSet=sel.ToHashSet();
        var chosen=sel.Select(i=>sheet.Placements[i]).ToList();
        var others=new List<NestingPlacement>(sheet.Placements.Count-sel.Count);
        for(int i=0;i<sheet.Placements.Count;i++)
            if(!selSet.Contains(i))others.Add(sheet.Placements[i]);

        sheet.Placements.Clear();
        selected.Clear();
        if(toFirst)
        {
            sheet.Placements.AddRange(chosen);
            sheet.Placements.AddRange(others);
            for(int i=0;i<chosen.Count;i++)selected.Add(i);
        }
        else
        {
            sheet.Placements.AddRange(others);
            int baseIdx=sheet.Placements.Count;
            sheet.Placements.AddRange(chosen);
            for(int i=0;i<chosen.Count;i++)selected.Add(baseIdx+i);
        }
        SelectedIndex=selected.Min();
        undo.Push(old);
        if(Session!=null&&stamp is { } b)
            Session.RecordChange("move-cut-order",toFirst?AppLoc.T("Перенос в начало очереди резки","Move to start of cut order"):AppLoc.T("Перенос в конец очереди резки","Move to end of cut order"),chosen.Select(p=>p.Id),b);
        Changed?.Invoke();Invalidate();
        message=toFirst?AppLoc.T("Выбранная деталь поставлена первой в очередь резки (#1).","Selected part moved to #1 in cut order."):AppLoc.T("Выбранная деталь перенесена в конец очереди резки.","Selected part moved to end of cut order.");
        return true;
    }

    public bool ToggleCustomMicrojointAt(double wx,double wy,double tolMm,double sizeMm,out string message,bool leadIn=true)
    {
        message="";
        if(ReviewMode){message=AppLoc.T("Завершите рассмотрение предложения ИИ.","Finish reviewing the AI proposal first.");return false;}
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count){message=AppLoc.T("Нет активного листа.","No active sheet.");return false;}
        var sheet=Data.Sheets[Sheet];
        var edges=CadGeometryOps.CollectSheetEdges(sheet);
        CadGeometryOps.SceneEdge? best=null;
        double bestD=Math.Max(2.0,tolMm);
        double hitX=wx,hitY=wy;

        foreach(var e in edges)
        {
            if(e.Target.IsGraphic||e.Layer!="CUT")continue;
            double d=DistanceToSceneEdge(e,wx,wy,out double px,out double py);
            if(d<=bestD){bestD=d;best=e;hitX=px;hitY=py;}
        }
        if(best==null)
        {
            message=AppLoc.T("Кликните прямо по режущему контуру детали для установки или снятия микроперемычки.","Click directly on a part cutting contour to add or remove a microjoint.");
            return false;
        }
        int pi=best.Target.PlacementIndex;
        if(pi<0||pi>=sheet.Placements.Count)return false;

        var old=CaptureState();
        var pl=sheet.Placements[pi];
        var curCam=pl.Cam??new PlacementCamSettings();
        var list=(curCam.CustomMicrojoints??Array.Empty<CustomMicrojoint>()).ToList();
        double removeTol=Math.Max(3.5,tolMm);
        int existingIdx=list.FindIndex(m=>Math.Sqrt((m.WorldX-hitX)*(m.WorldX-hitX)+(m.WorldY-hitY)*(m.WorldY-hitY))<=removeTol);
        if(existingIdx>=0)
        {
            list.RemoveAt(existingIdx);
            message=AppLoc.T("Ручная микроперемычка удалена.","Manual microjoint removed.");
        }
        else
        {
            list.Add(new CustomMicrojoint(Math.Round(hitX,3),Math.Round(hitY,3),Math.Max(0.3,sizeMm),leadIn));
            message=AppLoc.T($"Добавлена микроперемычка {sizeMm:0.##} мм в ({hitX:0.#}; {hitY:0.#}).", $"Added {sizeMm:0.##} mm microjoint at ({hitX:0.#}, {hitY:0.#}).");
        }
        sheet.Placements[pi]=pl with{Cam=curCam with{CustomMicrojoints=list.Count>0?list:null}};
        undo.Push(old);
        Changed?.Invoke();Invalidate();
        return true;
    }

    public bool SetContoursType(
        IReadOnlyList<(int PlacementIndex,int ContourIndex)> targets,
        string mode,
        bool applyToAllCopies,
        LaserCamOptions camOptions,
        out string message)
    {
        message="";
        if(ReviewMode){message=AppLoc.T("Завершите рассмотрение предложения ИИ.","Finish reviewing the AI proposal first.");return false;}
        if(Data==null||Sheet<0||Sheet>=Data.Sheets.Count){message=AppLoc.T("Нет активного листа.","No active sheet.");return false;}
        if(targets==null||targets.Count==0){message=AppLoc.T("Не выбраны контуры для изменения.","No contours selected.");return false;}

        string norm=(mode??"flip").Trim().ToLowerInvariant();
        if(norm is not ("outer" or "inner" or "flip" or "reset"))
            norm="flip";

        var sheet=Data.Sheets[Sheet];
        var byPlacement=new Dictionary<int,HashSet<int>>();
        foreach(var (pi,ci) in targets)
        {
            if(pi<0||pi>=sheet.Placements.Count||ci<0)continue;
            if(!byPlacement.TryGetValue(pi,out var set))byPlacement[pi]=set=new HashSet<int>();
            set.Add(ci);
        }
        if(byPlacement.Count==0){message=AppLoc.T("Не найдены допустимые контуры на активном листе.","No valid contours found on the active sheet.");return false;}

        var old=CaptureState();
        var stamp=Session?.Stamp();
        int changedCount=0;
        var changedIds=new HashSet<Guid>();
        var copyDeltas=new List<(PartDefinition Part,Dictionary<int,bool?> Changes)>();

        foreach(var (pi,ciSet) in byPlacement)
        {
            var pl=sheet.Placements[pi];
            Dictionary<int,bool>? curStates=null;
            if(norm=="flip")
            {
                var elems=PlacementGeometry.OnSheet(pl).Where(e=>e.Layer is "CUT" or "ENGRAVE").ToList();
                var pb=PlacementGeometry.PlacedCutBounds(pl);
                double dx=0,dy=0;
                var prepared=LaserCamEngine.PrepareElementSetContours(elems,camOptions,pl.Cam,Math.Max(pb.Width,pb.Height),ref dx,ref dy,pi);
                curStates=new Dictionary<int,bool>();
                foreach(var c in prepared)
                {
                    if(c.Layer=="CUT"&&c.IsClosed&&c.ContourIndex>=0)
                        curStates[c.ContourIndex]=c.IsOuter;
                }
            }

            var delta=new Dictionary<int,bool?>();
            foreach(int ci in ciSet)
            {
                if(norm=="reset")
                    delta[ci]=null;
                else if(norm=="outer")
                    delta[ci]=true;
                else if(norm=="inner")
                    delta[ci]=false;
                else if(curStates!=null&&curStates.TryGetValue(ci,out bool curIsOuter))
                    delta[ci]=!curIsOuter;
            }
            if(delta.Count==0)continue;

            var (updated,changed)=ApplyContourTypeDelta(pl,delta);
            if(changed)
            {
                sheet.Placements[pi]=updated;
                changedIds.Add(updated.Id);
                changedCount+=delta.Count;
            }
            if(applyToAllCopies)
                copyDeltas.Add((pl.Part,delta));
        }

        if(applyToAllCopies&&copyDeltas.Count>0)
        {
            foreach(var sh in Data.Sheets)
            {
                for(int idx=0;idx<sh.Placements.Count;idx++)
                {
                    var other=sh.Placements[idx];
                    foreach(var (part,delta) in copyDeltas)
                    {
                        if(!ReferenceEquals(other.Part,part))continue;
                        var (updated,changed)=ApplyContourTypeDelta(other,delta);
                        if(changed)
                        {
                            other=updated;
                            sh.Placements[idx]=updated;
                            changedIds.Add(updated.Id);
                            if(!ReferenceEquals(sh,sheet)||!byPlacement.ContainsKey(idx))
                                changedCount+=delta.Count;
                        }
                    }
                }
            }
        }

        if(changedIds.Count==0)
        {
            message=norm=="reset"
                ? AppLoc.T("У выбранных контуров уже включено автоопределение типа.","Selected contours already use automatic type detection.")
                : AppLoc.T("Тип выбранных контуров уже соответствует заданному.","Selected contours already have the requested type.");
            return false;
        }

        undo.Push(old);
        string opLabel=norm switch
        {
            "outer"=>AppLoc.T("Контуры → наружные","Contours → Outer"),
            "inner"=>AppLoc.T("Контуры → внутренние","Contours → Inner"),
            "reset"=>AppLoc.T("Контуры → автоопределение","Contours → Auto"),
            _=>AppLoc.T("Переключение контуров Нар. ↔ Вн.","Toggle contours Outer ↔ Inner")
        };
        if(Session!=null&&stamp is { } before)
            Session.RecordChange("contour-type",opLabel,changedIds,before);
        Changed?.Invoke();Invalidate();

        message=norm switch
        {
            "outer"=>AppLoc.T($"Контуров сделано наружными: {changedCount}. Врезка направлена снаружи контура.","Set {changedCount} contour(s) to Outer. Lead-in directed outside contour."),
            "inner"=>AppLoc.T($"Контуров сделано внутренними: {changedCount}. Врезка направлена внутрь контура.","Set {changedCount} contour(s) to Inner. Lead-in directed inside contour."),
            "reset"=>AppLoc.T($"Сброшен тип контуров на автоопределение: {changedCount}.","Reset {changedCount} contour(s) to automatic Outer/Inner."),
            _=>AppLoc.T($"Инвертирован тип контуров (Нар. ↔ Вн.): {changedCount}. Направление врезки обновлено.","Flipped {changedCount} contour(s) (Outer ↔ Inner). Lead-in direction updated.")
        };
        return true;
    }

    private static (NestingPlacement Updated,bool Changed) ApplyContourTypeDelta(NestingPlacement pl,IReadOnlyDictionary<int,bool?> delta)
    {
        var map=new Dictionary<int,bool>();
        if(pl.Cam?.ContourOverrides!=null)
            foreach(var ov in pl.Cam.ContourOverrides)
                map[ov.ContourIndex]=ov.IsOuter;

        bool changed=false;
        foreach(var (ci,val) in delta)
        {
            if(val.HasValue)
            {
                if(!map.TryGetValue(ci,out bool prev)||prev!=val.Value)
                {
                    map[ci]=val.Value;
                    changed=true;
                }
            }
            else
            {
                if(map.Remove(ci))
                    changed=true;
            }
        }
        if(!changed)return (pl,false);

        var nextList=map.OrderBy(kv=>kv.Key).Select(kv=>new ContourTypeOverride(kv.Key,kv.Value)).ToList();
        var baseCam=pl.Cam??new PlacementCamSettings();
        var nextCam=baseCam with{ContourOverrides=nextList.Count>0?nextList:null};
        return (pl with{Cam=nextCam},true);
    }

    private static double DistanceToSceneEdge(CadGeometryOps.SceneEdge e,double wx,double wy,out double px,out double py)
    {
        if(e.Kind==Consysto.FlatPattern.Geometry.ElementKind.Line)
        {
            double dx=e.X2-e.X1,dy=e.Y2-e.Y1,l2=dx*dx+dy*dy;
            double t=l2>1e-12?Math.Clamp(((wx-e.X1)*dx+(wy-e.Y1)*dy)/l2,0.02,0.98):0.5;
            px=e.X1+dx*t;py=e.Y1+dy*t;
            return Math.Sqrt((wx-px)*(wx-px)+(wy-py)*(wy-py));
        }
        double ang=Math.Atan2(wy-e.Y1,wx-e.X1);
        px=e.X1+e.Radius*Math.Cos(ang);
        py=e.Y1+e.Radius*Math.Sin(ang);
        return Math.Abs(Math.Sqrt((wx-e.X1)*(wx-e.X1)+(wy-e.Y1)*(wy-e.Y1))-e.Radius);
    }
}
