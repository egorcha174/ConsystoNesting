using Consysto.Nesting.Core;
using Consysto.FlatPattern.Geometry;
using System.Drawing.Drawing2D;

namespace Consysto.Nesting.Desktop;

/// <summary>Manual nesting editor. Every move is immediately verified by LayoutSafety.
/// Invalid intermediate drags are shown red and rolled back on mouse release.</summary>
internal sealed class LayoutEditorView:Panel
{
    public NestingResult? Data {get;set;}
    public int Sheet {get;set;}
    public int SelectedIndex {get;private set;}=-1;
    public Action<string>? Notify {get;set;}
    public Action? Changed {get;set;}
    public bool CurrentValid {get;private set;}=true;
    private bool dragging;
    private bool panning;
    private Point panStart;
    private double zoom=1,panX,panY;
    private Point dragStart;
    private NestingPlacement? original;
    private readonly Stack<(int sheet,int index,NestingPlacement old)> undo=new();

    public LayoutEditorView()
    {
        DoubleBuffered=true;TabStop=true;
        SetStyle(ControlStyles.Selectable,true);
        Cursor=Cursors.Cross;
    }
    public void ResetSelection(){SelectedIndex=-1;dragging=false;original=null;CurrentValid=true;Invalidate();}
    public void ClearHistory(){undo.Clear();zoom=1;panX=0;panY=0;ResetSelection();}

    public bool RotateSelected(double degrees)
    {
        if(Data==null || SelectedIndex<0 || dragging)return false;
        var list=Data.Sheets[Sheet].Placements;
        if(SelectedIndex>=list.Count)return false;
        var old=list[SelectedIndex];
        list[SelectedIndex]=PlacementGeometry.RotateAroundCenter(old,degrees);
        if(!LayoutSafety.Validate(Data,Sheet,out var reason))
        {
            list[SelectedIndex]=old;Notify?.Invoke("Поворот отклонён: "+reason);Invalidate();return false;
        }
        undo.Push((Sheet,SelectedIndex,old));
        Notify?.Invoke($"Поворот: {list[SelectedIndex].RotationDegrees:0.##}° · Ctrl+Z — отмена");
        Changed?.Invoke();Invalidate();return true;
    }

    public bool MoveSelected(double dx,double dy)
    {
        if(Data==null||SelectedIndex<0||dragging)return false;
        var list=Data.Sheets[Sheet].Placements;
        if(SelectedIndex>=list.Count)return false;
        var old=list[SelectedIndex];
        list[SelectedIndex]=old with {OriginX=old.OriginX+dx,OriginY=old.OriginY+dy};
        if(!LayoutSafety.Validate(Data,Sheet,out var reason))
        {
            list[SelectedIndex]=old;Notify?.Invoke("Сдвиг отклонён: "+reason);Invalidate();return false;
        }
        undo.Push((Sheet,SelectedIndex,old));
        Notify?.Invoke($"Позиция: X={list[SelectedIndex].OriginX:0.###}; Y={list[SelectedIndex].OriginY:0.###} мм");
        Changed?.Invoke();Invalidate();return true;
    }

    public void Undo()
    {
        if(Data==null||dragging||undo.Count==0)return;
        var (sheet,index,old)=undo.Pop();
        if(sheet>=Data.Sheets.Count||index>=Data.Sheets[sheet].Placements.Count)return;
        Data.Sheets[sheet].Placements[index]=old;
        Sheet=sheet;SelectedIndex=index;CurrentValid=true;
        Notify?.Invoke("Последнее перемещение или поворот отменены.");
        Changed?.Invoke();Invalidate();
    }

    private (double scale,double x,double y) Projection()
    {
        if(Data==null)return (0,0,0);
        var o=Data.Options;
        double sc=Math.Min((Width-56)/o.SheetWidthMm,(Height-70)/o.SheetHeightMm);
        return (sc*zoom,(Width-o.SheetWidthMm*sc)/2+panX,(Height-o.SheetHeightMm*sc)/2+panY);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(Data==null)return;
        if(e.Button==MouseButtons.Middle){panning=true;panStart=e.Location;Capture=true;Cursor=Cursors.SizeAll;return;}
        if(e.Button!=MouseButtons.Left)return;
        Focus();
        var (scale,x,y)=Projection();
        if(scale<=0)return;
        var list=Data.Sheets[Sheet].Placements;
        int found=-1;
        for(int i=list.Count-1;i>=0;i--)
        {
            var b=PlacementGeometry.PlacedCutBounds(list[i]);
            double px=(e.X-x)/scale,py=Data.Options.SheetHeightMm-(e.Y-y)/scale;
            if(px>=b.MinX&&px<=b.MaxX&&py>=b.MinY&&py<=b.MaxY){found=i;break;}
        }
        SelectedIndex=found;
        if(found>=0)
        {
            dragging=true;dragStart=e.Location;original=list[found];Capture=true;
            Notify?.Invoke($"Выбрана {original.Part.Name} · {original.RotationDegrees:0.#}° · тяните мышью");
        }
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(panning){panX+=e.X-panStart.X;panY+=e.Y-panStart.Y;panStart=e.Location;Invalidate();return;}
        if(!dragging||original==null||Data==null||SelectedIndex<0)return;
        var (scale,_,_)=Projection();if(scale<=0)return;
        var changed=original with {
            OriginX=original.OriginX+(e.X-dragStart.X)/scale,
            OriginY=original.OriginY-(e.Y-dragStart.Y)/scale
        };
        Data.Sheets[Sheet].Placements[SelectedIndex]=changed;
        CurrentValid=LayoutSafety.Validate(Data,Sheet,out var reason);
        Notify?.Invoke(CurrentValid?
            $"X={changed.OriginX:0.##}; Y={changed.OriginY:0.##} мм · отпустите мышь для фиксации":
            "Недопустимая позиция: "+reason);
        Changed?.Invoke();Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(panning){panning=false;Capture=false;Cursor=Cursors.Cross;return;}
        if(!dragging||original==null||Data==null||SelectedIndex<0)return;
        Capture=false;
        var list=Data.Sheets[Sheet].Placements;
        if(!LayoutSafety.Validate(Data,Sheet,out var reason))
        {
            list[SelectedIndex]=original;
            Notify?.Invoke("Перемещение отменено: "+reason);
        }
        else if(!Equals(list[SelectedIndex],original))
        {
            undo.Push((Sheet,SelectedIndex,original));
            Notify?.Invoke("Положение сохранено. Ctrl+Z — отмена.");
        }
        dragging=false;original=null;CurrentValid=true;
        Changed?.Invoke();Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if(Data!=null&&ModifierKeys.HasFlag(Keys.Control))
        {
            var (oldScale,ox,oy)=Projection();
            if(oldScale<=0)return;
            double worldX=(e.X-ox)/oldScale,worldY=(e.Y-oy)/oldScale;
            zoom=Math.Clamp(zoom*(e.Delta>0?1.2:1/1.2),0.5,20);
            var (newScale,newX,newY)=Projection();
            panX+=e.X-(newX+worldX*newScale);
            panY+=e.Y-(newY+worldY*newScale);
            Invalidate();return;
        }
        double angle=ModifierKeys.HasFlag(Keys.Shift)?1:15;
        RotateSelected(e.Delta>0?angle:-angle);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if(e.Button==MouseButtons.Left){
            if(dragging && original!=null && Data!=null && SelectedIndex>=0)
                Data.Sheets[Sheet].Placements[SelectedIndex]=original;
            dragging=false;original=null;CurrentValid=true;
            zoom=1;panX=panY=0;Changed?.Invoke();Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;g.Clear(Color.White);
        if(Data==null)
        {
            TextRenderer.DrawText(g,"Добавьте DXF и выполните раскладку",new Font("Segoe UI",13),ClientRectangle,
                Color.Gray,TextFormatFlags.VerticalCenter|TextFormatFlags.HorizontalCenter);
            return;
        }
        var o=Data.Options;
        var (scale,x0,y0)=Projection();if(scale<=0)return;
        var sheet=new RectangleF((float)x0,(float)y0,(float)(o.SheetWidthMm*scale),(float)(o.SheetHeightMm*scale));
        using var sheetFill=new SolidBrush(Color.FromArgb(240,243,246));
        g.FillRectangle(sheetFill,sheet);g.DrawRectangle(Pens.DarkSlateGray,sheet.X,sheet.Y,sheet.Width,sheet.Height);
        PointF Pt(double x,double y)=>new((float)(x0+x*scale),(float)(y0+(o.SheetHeightMm-y)*scale));
        var placements=Data.Sheets[Sheet].Placements;
        using var normalPen=new Pen(Color.FromArgb(25,91,132),1.45f);
        using var selectPen=new Pen(Color.FromArgb(0,116,176),2.5f);
        using var invalidPen=new Pen(Color.FromArgb(214,57,65),2.6f);
        using var engravingPen=new Pen(Color.FromArgb(175,63,129),1.5f);
        using var selectedFill=new SolidBrush(Color.FromArgb(35,20,130,204));
        using var invalidFill=new SolidBrush(Color.FromArgb(48,214,57,65));
        using var dashPen=new Pen(Color.FromArgb(29,110,164),0.8f){DashStyle=DashStyle.Dash};
        for(int i=0;i<placements.Count;i++)
        {
            var p=placements[i];
            var b=PlacementGeometry.PlacedCutBounds(p);
            var box=new RectangleF((float)(x0+b.MinX*scale),
                (float)(y0+(o.SheetHeightMm-b.MaxY)*scale),
                (float)(b.Width*scale),(float)(b.Height*scale));
            bool chosen=i==SelectedIndex;
            if(chosen)
            {
                g.FillRectangle(CurrentValid?selectedFill:invalidFill,box);
                g.DrawRectangle(CurrentValid?dashPen:invalidPen,box.X,box.Y,box.Width,box.Height);
            }
            foreach(var edge in PlacementGeometry.OnSheet(p).Where(e=>e.Layer is "CUT" or "ENGRAVE"))
            {
                var pen=edge.Layer=="ENGRAVE"?engravingPen:chosen?(CurrentValid?selectPen:invalidPen):normalPen;
                if(edge.Kind==ElementKind.Line)
                {
                    g.DrawLine(pen,Pt(edge.X,edge.Y),Pt(edge.X2,edge.Y2));continue;
                }
                int n=edge.Kind==ElementKind.Circle?96:Math.Max(3,(int)Math.Ceiling(Math.Abs(edge.SweepDegrees)/3));
                double start=edge.Kind==ElementKind.Circle?0:edge.StartDegrees;
                double sweep=edge.Kind==ElementKind.Circle?360:edge.SweepDegrees;
                var pts=Enumerable.Range(0,n+1).Select(k=>
                {
                    double rad=(start+sweep*k/n)*Math.PI/180;
                    return Pt(edge.X+edge.Radius*Math.Cos(rad),edge.Y+edge.Radius*Math.Sin(rad));
                }).ToArray();
                g.DrawLines(pen,pts);
            }
            if(chosen)
            {
                TextRenderer.DrawText(g,$"{p.Part.Name}  ·  {p.RotationDegrees:0.##}°",Font,
                    new Rectangle((int)box.Left,(int)Math.Max(25,box.Top-26),Math.Max(100,(int)box.Width),25),
                    CurrentValid?Color.FromArgb(11,92,145):Color.Firebrick,
                    TextFormatFlags.EndEllipsis|TextFormatFlags.SingleLine);
            }
        }
        TextRenderer.DrawText(g,$"Лист {Sheet+1}/{Data.Sheets.Count}  ·  {o.SheetWidthMm:0} × {o.SheetHeightMm:0} мм  ·  зазор {o.GapMm:0.#} мм",
            Font,new Rectangle(7,5,Width-12,25),Color.FromArgb(57,74,89));
    }
}



