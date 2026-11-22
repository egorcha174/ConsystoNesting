using Consysto.Nesting.Core;
using Consysto.FlatPattern.Geometry;
using System.Drawing.Drawing2D;

namespace Consysto.Nesting.Desktop;

/// <summary>Interactive multi-part CAD selection and manual nesting editor.</summary>
internal sealed class LayoutEditorView:Panel
{
    public NestingResult? Data {get;set;}
    public int Sheet {get;set;}
    public int SelectedIndex {get;private set;}=-1;
    public IReadOnlyList<int> SelectedIndices=>selected.Order().ToArray();
    public int SelectionCount=>selected.Count;
    public Action<string>? Notify {get;set;}
    public Action? Changed {get;set;}
    public bool CurrentValid {get;private set;}=true;
    /// <summary>When true (a proposal from the agent awaits a decision) every
    /// mutating command is refused; panning, zoom and selection stay alive.</summary>
    public bool ReviewMode {get;set;}
    private HashSet<int> invalidParts=new();

    private readonly HashSet<int> selected=new();
    private sealed record EditSnapshot(
        NestingPlacement[][] Sheets,int ActiveSheet,int[] Selected,int ActiveIndex,
        PartDefinition[]? Parts,Dictionary<string,LayerOperation>[]? Maps,
        NestingPlacement[]? Clipboard,bool ClipboardCut);
    private readonly Stack<EditSnapshot> undo=new();
    private EditSnapshot? dragSnapshot;
    private NestingPlacement[]? clipboard;
    private bool clipboardCut;
    public List<PartDefinition>? SourceParts {get;set;}
    public List<Dictionary<string,LayerOperation>>? SourceMappings {get;set;}
    /// <summary>Domain command layer shared with the optimizer and MCP.</summary>
    public LayoutSession? Session {get;set;}
    public bool HasPendingCut=>clipboardCut && clipboard is {Length:>0};

    private EditSnapshot CaptureState()
    {
        if(Data==null)throw new InvalidOperationException("No layout");
        return new EditSnapshot(
            Data.Sheets.Select(s=>s.Placements.ToArray()).ToArray(),Sheet,
            selected.ToArray(),SelectedIndex,SourceParts?.ToArray(),
            SourceMappings?.Select(m=>new Dictionary<string,LayerOperation>(m,
                StringComparer.OrdinalIgnoreCase)).ToArray(),
            clipboard?.ToArray(),clipboardCut);
    }
    private void Restore(EditSnapshot snap)
    {
        if(Data==null)return;
        while(Data.Sheets.Count>snap.Sheets.Length)
            Data.Sheets.RemoveAt(Data.Sheets.Count-1);
        while(Data.Sheets.Count<snap.Sheets.Length)
            Data.Sheets.Add(new NestingSheet{Index=Data.Sheets.Count});
        for(int i=0;i<snap.Sheets.Length;i++)
        {
            Data.Sheets[i].Placements.Clear();
            Data.Sheets[i].Placements.AddRange(snap.Sheets[i]);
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
        undo.Clear();dragSnapshot=null;dragStamp=null;clipboard=null;clipboardCut=false;zoom=1;panX=panY=0;ResetSelection();
    }
    public void SelectAll()
    {
        if(Data==null)return;
        selected.Clear();
        for(int i=0;i<Data.Sheets[Sheet].Placements.Count;i++)selected.Add(i);
        SelectedIndex=selected.Count>0?selected.Max():-1;
        Changed?.Invoke();Invalidate();ReportSelection();
    }
    public void FitSheet(){zoom=1;panX=panY=0;Invalidate();}
    public void FitSelection()
    {
        if(Data==null||selected.Count==0){FitSheet();return;}
        var list=Data.Sheets[Sheet].Placements;
        var bounds=selected.Select(i=>PlacementGeometry.PlacedCutBounds(list[i])).ToArray();
        double x1=bounds.Min(b=>b.MinX),x2=bounds.Max(b=>b.MaxX),
               y1=bounds.Min(b=>b.MinY),y2=bounds.Max(b=>b.MaxY);
        var o=Data.Options;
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
        if(selected.Count>0)Notify?.Invoke($"Выбрано деталей: {selected.Count}. Можно перемещать, поворачивать и выравнивать группу.");
        else Notify?.Invoke("Выделение снято.");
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
        if(ok){undo.Push(beforeState);Notify?.Invoke($"Поворот {selected.Count} дет. на {degrees:0.##}° · Ctrl+Z — отмена");}
        else Notify?.Invoke("Поворот отклонён: "+reason);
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
        if(ok){undo.Push(beforeState);Notify?.Invoke($"Сдвиг {selected.Count} деталей: X={dx:0.##}, Y={dy:0.##} мм");}
        else Notify?.Invoke("Сдвиг отклонён: "+reason);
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
        if(ok){undo.Push(beforeState);Notify?.Invoke($"Выравнивание {selected.Count} деталей по опорной: {alignment}");}
        else Notify?.Invoke("Выравнивание отклонено: "+reason);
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
        if(ok){undo.Push(beforeState);Notify?.Invoke($"Равные интервалы: {axis}, {selected.Count} деталей");}
        else Notify?.Invoke("Распределение отклонено: "+reason);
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
            Notify?.Invoke("Зеркальное отражение выполнено. Проверьте технологическую допустимость.");
        }
        else Notify?.Invoke("Зеркалирование не выполнено: "+reason);
        Revalidate();Changed?.Invoke();Invalidate();
        return ok;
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
        Notify?.Invoke($"Создан лист {index+1}.");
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
        if(!ok){Notify?.Invoke("Перенос отклонён: "+reason);return false;}
        undo.Push(old);
        Sheet=destination;selected.Clear();
        int end=Data.Sheets[destination].Placements.Count;
        for(int i=start;i<end;i++)selected.Add(i);
        SelectedIndex=selected.Count>0?selected.Max():-1;
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke($"Перенесено {end-start} деталей на лист {destination+1}. "+
            (CurrentValid?"":"Расположение пока содержит ошибки."));
        return true;
    }

    public void CopySelection()
    {
        if(Data==null||selected.Count==0)return;
        clipboard=selected.Order().Select(i=>Data.Sheets[Sheet].Placements[i]).ToArray();
        clipboardCut=false;
        Notify?.Invoke($"Скопировано {clipboard.Length} деталей. Ctrl+V вставит новые экземпляры.");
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
            Session.RecordChange("cut",$"Вырезано {removed.Length} деталей",
                removed.Select(p=>p.Id),before);
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke($"Вырезано {clipboard.Length} деталей. Переключите лист и нажмите Ctrl+V.");
    }

    public bool PasteSelection()
    {
        if(ReviewMode||Data==null||clipboard is not {Length:>0})return false;
        if(!clipboardCut && (SourceParts==null||SourceMappings==null))
        {
            Notify?.Invoke("Копирование требует перечень исходных деталей.");return false;
        }
        var old=CaptureState();
        var stamp=Session?.Stamp();
        var list=Data.Sheets[Sheet].Placements;
        int start=list.Count;
        foreach(var item in clipboard)
        {
            PartDefinition p=item.Part;
            if(!clipboardCut)
            {
                int index=SourceParts!.FindIndex(x=>ReferenceEquals(x,p));
                if(index<0){Restore(old);Notify?.Invoke("Источник копии не найден.");return false;}
                // A duplicate is an independent 1-piece row: the requested quantity
                // increases, and project persistence remains exact and reversible.
                p=p with{Quantity=1};
                SourceParts.Add(p);
                SourceMappings!.Add(new Dictionary<string,LayerOperation>(SourceMappings[index],
                    StringComparer.OrdinalIgnoreCase));
            }
            list.Add(item with {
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
            Session.RecordChange("paste",$"Вставлено {list.Count-start} деталей",
                list.Skip(start).Select(p=>p.Id),before);
        Revalidate();Changed?.Invoke();Invalidate();
        Notify?.Invoke($"Вставлено {list.Count-start} деталей. "+
            (CurrentValid?"":"Устраните пересечения перед экспортом."));
        return true;
    }
    public void Undo()
    {
        if(ReviewMode||Data==null||dragging||boxing||undo.Count==0)return;
        var stamp=Session?.Stamp();
        Restore(undo.Pop());
        if(Session!=null&&stamp is { } before)
            Session.RecordChange("undo","Отмена последнего действия",
                Array.Empty<Guid>(),before);
        Notify?.Invoke("Последнее действие отменено.");
    }
    private (double scale,double x,double y) Projection()
    {
        if(Data==null)return(0,0,0);
        var o=Data.Options;
        double sc=Math.Min((Width-56)/o.SheetWidthMm,(Height-70)/o.SheetHeightMm);
        return(sc*zoom,(Width-o.SheetWidthMm*sc)/2+panX,(Height-o.SheetHeightMm*sc)/2+panY);
    }
    private (double x,double y) ToWorld(Point px)
    {
        var (scale,x,y)=Projection();
        if(scale<=0||Data==null)return(0,0);
        return((px.X-x)/scale,Data.Options.SheetHeightMm-(px.Y-y)/scale);
    }
    private static Bounds2D FrameBounds((double x,double y) a,(double x,double y) b)=>
        new(Math.Min(a.x,b.x),Math.Min(a.y,b.y),Math.Max(a.x,b.x),Math.Max(a.y,b.y));

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(Data==null)return;
        if(e.Button==MouseButtons.Middle)
        {
            panning=true;panStart=e.Location;Capture=true;Cursor=Cursors.SizeAll;return;
        }
        if(e.Button!=MouseButtons.Left)return;
        Focus();dragStart=e.Location;frameEnd=e.Location;
        var (scale,_,_)=Projection();if(scale<=0)return;
        var (x,y)=ToWorld(e.Location);
        int hit=-1;
        var placements=Data.Sheets[Sheet].Placements;
        try
        {
            for(int i=placements.Count-1;i>=0;i--)
                if(LayoutSelection.Hit(placements[i],x,y,Math.Max(0.05,4/scale))){hit=i;break;}
        }
        catch(Exception ex){Notify?.Invoke("Ошибка выделения: "+ex.Message);return;}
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
                Notify?.Invoke("Есть предложение ИИ — примените или отклоните его.");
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
        CurrentValid=LayoutSafety.Validate(Data,Sheet,out var reason);
        if(CurrentValid)invalidParts.Clear();
        Notify?.Invoke(CurrentValid?
            $"Перенос группы: ΔX={dx:0.##}, ΔY={dy:0.##} мм · выделено {selected.Count}":
            "Недопустимая позиция: "+reason);
        Changed?.Invoke();Invalidate();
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
                    Notify?.Invoke((full?"Оконное":"Секущее")+" выделение: "+selected.Count+" деталей.");
                }
                catch(Exception ex){Notify?.Invoke("Ошибка рамочного выделения: "+ex.Message);}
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
                    Session.RecordChange("drag",$"Перенос {selected.Count} дет.",
                        selected.Order().Select(i=>Data.Sheets[Sheet].Placements[i].Id),before);
                Revalidate();
                Notify?.Invoke(CurrentValid?
                    $"Перемещено деталей: {dragOriginal.Count}. Ctrl+Z — отмена.":
                    "Черновое пересечение оставлено: исправьте его до экспорта DXF.");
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
            TextRenderer.DrawText(g,"Добавьте DXF и выполните раскладку",
                new Font("Segoe UI",13),ClientRectangle,Color.Gray,
                TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
            return;
        }
        var o=Data.Options;
        var (scale,x0,y0)=Projection();if(scale<=0)return;
        PointF Point(double x,double y)=>new((float)(x0+x*scale),
            (float)(y0+(o.SheetHeightMm-y)*scale));
        var sheet=new RectangleF((float)x0,(float)y0,
            (float)(o.SheetWidthMm*scale),(float)(o.SheetHeightMm*scale));
        using var bg=new SolidBrush(Color.FromArgb(237,242,245));
        g.FillRectangle(bg,sheet);g.DrawRectangle(Pens.DarkSlateGray,
            sheet.X,sheet.Y,sheet.Width,sheet.Height);
        var placements=Data.Sheets[Sheet].Placements;
        using var normalPen=new Pen(Color.FromArgb(30,87,120),1.35f);
        using var selectedPen=new Pen(Color.FromArgb(122,55,201),2.2f);
        using var draggingPen=new Pen(Color.FromArgb(220,41,50),2.7f);
        using var conflictPen=new Pen(Color.FromArgb(238,137,21),2.45f);
        using var engravePen=new Pen(Color.FromArgb(172,68,129),1.2f);        for(int i=0;i<placements.Count;i++)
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
        string header=$"Лист {Sheet+1}/{Data.Sheets.Count} · {o.SheetWidthMm:0} × {o.SheetHeightMm:0} мм"+
                      $" · зазор {o.GapMm:0.#} мм · выбрано: {selected.Count}";
        if(!CurrentValid)header+="  |  ЧЕРНОВИК: ошибки, экспорт DXF запрещён";
        TextRenderer.DrawText(g,header,Font,
            new Rectangle(7,5,Math.Max(1,Width-12),25),
            CurrentValid?Color.FromArgb(48,72,87):Color.Firebrick,TextFormatFlags.EndEllipsis);
    }
}
