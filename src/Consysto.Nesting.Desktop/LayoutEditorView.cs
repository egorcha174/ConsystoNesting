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

    private readonly HashSet<int> selected=new();
    private readonly Stack<(int sheet,IReadOnlyList<PlacementSnapshot> before)> undo=new();
    private IReadOnlyList<PlacementSnapshot>? dragOriginal;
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
        CurrentValid=true;Changed?.Invoke();Invalidate();
    }
    public void ClearHistory()
    {
        undo.Clear();zoom=1;panX=panY=0;ResetSelection();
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
        if(Data==null||selected.Count==0||dragging||boxing)return false;
        bool ok=LayoutGroupCommands.Rotate(Data,Sheet,selected,degrees,
            selected.Count>1&&!individually,out var reason,out var before);
        if(ok){undo.Push((Sheet,before));Notify?.Invoke($"Поворот {selected.Count} дет. на {degrees:0.##}° · Ctrl+Z — отмена");}
        else Notify?.Invoke("Поворот отклонён: "+reason);
        CurrentValid=true;Changed?.Invoke();Invalidate();return ok;
    }
    public bool MoveSelected(double dx,double dy)
    {
        if(Data==null||selected.Count==0||dragging||boxing)return false;
        bool ok=LayoutGroupCommands.Translate(Data,Sheet,selected,dx,dy,out var reason,out var before);
        if(ok){undo.Push((Sheet,before));Notify?.Invoke($"Сдвиг {selected.Count} деталей: X={dx:0.##}, Y={dy:0.##} мм");}
        else Notify?.Invoke("Сдвиг отклонён: "+reason);
        CurrentValid=true;Changed?.Invoke();Invalidate();return ok;
    }
    public bool AlignSelected(LayoutAlignment alignment)
    {
        if(Data==null||selected.Count<2)return false;
        bool ok=LayoutGroupCommands.Align(Data,Sheet,selected,SelectedIndex,alignment,out var reason,out var before);
        if(ok){undo.Push((Sheet,before));Notify?.Invoke($"Выравнивание {selected.Count} деталей по опорной: {alignment}");}
        else Notify?.Invoke("Выравнивание отклонено: "+reason);
        CurrentValid=true;Changed?.Invoke();Invalidate();return ok;
    }
    public bool DistributeSelected(LayoutDistribution axis)
    {
        if(Data==null||selected.Count<3)return false;
        bool ok=LayoutGroupCommands.Distribute(Data,Sheet,selected,axis,out var reason,out var before);
        if(ok){undo.Push((Sheet,before));Notify?.Invoke($"Равные интервалы: {axis}, {selected.Count} деталей");}
        else Notify?.Invoke("Распределение отклонено: "+reason);
        CurrentValid=true;Changed?.Invoke();Invalidate();return ok;
    }
    public void Undo()
    {
        if(Data==null||dragging||boxing||undo.Count==0)return;
        var (sheet,before)=undo.Pop();
        if(sheet>=Data.Sheets.Count)return;
        LayoutGroupCommands.Restore(Data,sheet,before);
        Sheet=sheet;selected.Clear();
        foreach(var item in before)selected.Add(item.Index);
        SelectedIndex=before.Last().Index;CurrentValid=true;
        Notify?.Invoke("Групповое действие отменено.");Changed?.Invoke();Invalidate();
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
            dragOriginal=LayoutGroupCommands.Snapshot(Data,Sheet,selected);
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
            if(!LayoutSafety.Validate(Data,Sheet,out var reason))
            {
                LayoutGroupCommands.Restore(Data,Sheet,dragOriginal);
                Notify?.Invoke("Групповое перемещение отменено: "+reason);
            }
            else if(dragOriginal.Any(p=>!Equals(Data.Sheets[Sheet].Placements[p.Index],p.Before)))
            {
                undo.Push((Sheet,dragOriginal));
                Notify?.Invoke($"Перемещено деталей: {dragOriginal.Count}. Ctrl+Z — отмена.");
            }
            dragOriginal=null;CurrentValid=true;Changed?.Invoke();Invalidate();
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
        using var selectedPen=new Pen(Color.FromArgb(0,110,192),2.2f);
        using var invalidPen=new Pen(Color.FromArgb(207,44,56),2.5f);
        using var engravePen=new Pen(Color.FromArgb(172,68,129),1.2f);
        using var selectedFill=new SolidBrush(Color.FromArgb(35,20,126,207));
        using var invalidFill=new SolidBrush(Color.FromArgb(50,217,59,59));
        using var bboxPen=new Pen(Color.FromArgb(31,116,175),.8f)
            {DashStyle=DashStyle.Dash};
        for(int i=0;i<placements.Count;i++)
        {
            var placement=placements[i];
            var b=PlacementGeometry.PlacedCutBounds(placement);
            var rect=RectangleF.FromLTRB((float)(x0+b.MinX*scale),
                (float)(y0+(o.SheetHeightMm-b.MaxY)*scale),
                (float)(x0+b.MaxX*scale),
                (float)(y0+(o.SheetHeightMm-b.MinY)*scale));
            bool chosen=selected.Contains(i);
            if(chosen)
            {
                g.FillRectangle(CurrentValid?selectedFill:invalidFill,rect);
                g.DrawRectangle(CurrentValid?bboxPen:invalidPen,rect.X,rect.Y,rect.Width,rect.Height);
            }
            foreach(var edge in PlacementGeometry.OnSheet(placement).Where(x=>x.Layer is "CUT" or "ENGRAVE"))
            {
                var pen=edge.Layer=="ENGRAVE"?engravePen:
                    chosen?(CurrentValid?selectedPen:invalidPen):normalPen;
                if(edge.Kind==ElementKind.Line)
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
                    CurrentValid?Color.FromArgb(11,82,140):Color.Firebrick,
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
        TextRenderer.DrawText(g,header,Font,
            new Rectangle(7,5,Math.Max(1,Width-12),25),
            Color.FromArgb(48,72,87),TextFormatFlags.EndEllipsis);
    }
}
