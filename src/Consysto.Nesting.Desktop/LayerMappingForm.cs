using Consysto.Nesting.Core;
using Consysto.FlatPattern.Geometry;
using System.Drawing.Drawing2D;

namespace Consysto.Nesting.Desktop;

/// <summary>One explicit process assignment per source layer. Layer 0 has no assumed meaning.</summary>
internal sealed class LayerMappingForm:Form
{
    private static readonly string[] Names={"Не назначено","Рез","Гравировка","Линия гиба","Игнорировать"};
    private readonly DxfLayerInspection source;
    private readonly DataGridView grid=new(){Dock=DockStyle.Fill,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,
        BackgroundColor=Color.White,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,
        MultiSelect=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect};
    private readonly LayerSourcePreview preview=new(){Dock=DockStyle.Fill,BackColor=Color.White};
    private readonly Label summary=new(){AutoSize=true,ForeColor=Color.FromArgb(85,97,108)};
    private readonly CheckBox applyForBatch=new(){Text="Применить к другим DXF с таким же набором слоёв в этой загрузке",AutoSize=true};
    public bool ApplyForBatch=>applyForBatch.Checked;
    public IReadOnlyDictionary<string,LayerOperation> Assignments=>Values();
    public LayerMappingForm(DxfLayerInspection inspection,IReadOnlyDictionary<string,LayerOperation>? initial=null)
    {
        source=inspection;
        Text="Назначение технологических операций по слоям";
        StartPosition=FormStartPosition.CenterParent;ShowInTaskbar=false;
        MinimumSize=new Size(800,490);Size=new Size(1020,610);
        Font=new Font("Segoe UI",10);BackColor=Color.FromArgb(242,246,249);
        var root=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=4,Padding=new Padding(16)};
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,86));
        root.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,75));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,52));Controls.Add(root);
        root.Controls.Add(new Label{
            Text=$"Файл: {Path.GetFileName(source.Path)}\nНазначьте операцию каждому исходному слою. Слой «0» не имеет заранее заданного назначения.",
            Dock=DockStyle.Fill,AutoEllipsis=true,ForeColor=Color.FromArgb(37,62,77),
            Font=new Font("Segoe UI",10.2f)},0,0);
        var splitter=new SplitContainer{Dock=DockStyle.Fill};root.Controls.Add(splitter,0,1);
        Shown+=(_,_)=>{var usable=splitter.ClientSize.Width-splitter.SplitterWidth;
            if(usable>=560){splitter.Panel1MinSize=260;splitter.Panel2MinSize=260;
                splitter.SplitterDistance=Math.Clamp((int)(usable*.47),260,usable-260);}};
        splitter.Panel1.Controls.Add(grid);
        grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Layer",HeaderText="Слой DXF",ReadOnly=true,FillWeight=38});
        grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Count",HeaderText="Объекты",ReadOnly=true,FillWeight=20});
        var column=new DataGridViewComboBoxColumn{Name="Operation",HeaderText="Операция",FillWeight=42,FlatStyle=FlatStyle.Flat};
        column.Items.AddRange(Names.Cast<object>().ToArray());grid.Columns.Add(column);
        foreach(var layer in source.Layers)
        {
            var operation=initial?.TryGetValue(layer.Name,out var previous)==true?previous:layer.Suggested;
            grid.Rows.Add(layer.Name,layer.ElementCount,Names[(int)operation]);
        }
        grid.CurrentCellDirtyStateChanged+=(_,_)=>{if(grid.IsCurrentCellDirty)grid.CommitEdit(DataGridViewDataErrorContexts.Commit);};
        grid.CellValueChanged+=(_,_)=>RefreshMapping();
        grid.DataError+=(_,e)=>{e.ThrowException=false;};
        preview.Source=source.Source;splitter.Panel2.Controls.Add(preview);
        var bottom=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false};
        bottom.Controls.Add(summary);bottom.Controls.Add(applyForBatch);
        root.Controls.Add(bottom,0,2);
        var controls=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};
        var accept=new Button{Text="Применить и импортировать",AutoSize=true,Height=36,BackColor=Color.FromArgb(45,105,137),ForeColor=Color.White,FlatStyle=FlatStyle.Flat};
        accept.Click+=(_,_)=>Apply();
        var cancel=new Button{Text="Отмена",AutoSize=true,Height=36,DialogResult=DialogResult.Cancel};
        controls.Controls.Add(accept);controls.Controls.Add(cancel);root.Controls.Add(controls,0,3);
        CancelButton=cancel;RefreshMapping();
    }
    private Dictionary<string,LayerOperation> Values()
    {
        var output=new Dictionary<string,LayerOperation>(StringComparer.OrdinalIgnoreCase);
        foreach(DataGridViewRow row in grid.Rows)
        {
            string name=(string)row.Cells[0].Value;
            string? displayed=row.Cells[2].Value?.ToString();
            int index=Array.IndexOf(Names,displayed);
            output[name]=index<0?LayerOperation.Unassigned:(LayerOperation)index;
        }
        return output;
    }
    private void RefreshMapping()
    {
        if(grid.Rows.Count==0)return;
        var values=Values();preview.Mapping=values;preview.Invalidate();
        int cut=0,engrave=0,bend=0,ignored=0,missing=0;
        foreach(var layer in source.Layers)
        {
            switch(values[layer.Name])
            {
                case LayerOperation.Cut:cut+=layer.ElementCount;break;
                case LayerOperation.Engrave:engrave+=layer.ElementCount;break;
                case LayerOperation.Bend:bend+=layer.ElementCount;break;
                case LayerOperation.Ignore:ignored+=layer.ElementCount;break;
                default:missing+=layer.ElementCount;break;
            }
        }
        summary.Text=$"Рез: {cut}  |  Гравировка: {engrave}  |  Линии гиба: {bend}  |  Исключено: {ignored}  |  Без назначения: {missing}\n"+
            "DXF экспорта: CUT + ENGRAVE. Гибы и исключённые слои в экспорт не входят.";
    }
    private void Apply()
    {
        grid.EndEdit();var values=Values();
        var missing=values.Where(x=>x.Value==LayerOperation.Unassigned).Select(x=>x.Key).ToArray();
        if(missing.Length>0){MessageBox.Show(this,"Не назначены операции слоям: "+string.Join(", ",missing),"Не все слои определены",MessageBoxButtons.OK,MessageBoxIcon.Warning);return;}
        if(!values.Values.Contains(LayerOperation.Cut))
        {MessageBox.Show(this,"Нужен хотя бы один слой резки.","Отсутствует резка",MessageBoxButtons.OK,MessageBoxIcon.Warning);return;}
        try{DxfLayerMapping.Build(source,1,values);DialogResult=DialogResult.OK;Close();}
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Проверка назначений",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }
}

internal sealed class LayerSourcePreview:Panel
{
    public DxfDrawing? Source {get;set;}
    public IReadOnlyDictionary<string,LayerOperation> Mapping {get;set;}=
        new Dictionary<string,LayerOperation>(StringComparer.OrdinalIgnoreCase);
    public LayerSourcePreview(){DoubleBuffered=true;}
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);var g=e.Graphics;g.Clear(Color.White);g.SmoothingMode=SmoothingMode.AntiAlias;
        if(Source==null||Source.Elements.Count==0)return;
        var bounds=GeometryBounds.Of(Source.Elements);
        double w=Math.Max(bounds.Width,1),h=Math.Max(bounds.Height,1);
        double scale=Math.Min((Width-34)/w,(Height-65)/h);
        if(scale<=0||!double.IsFinite(scale))return;
        double ox=(Width-w*scale)/2,oy=30+(Height-65-h*scale)/2;
        PointF P(double x,double y)=>new((float)(ox+(x-bounds.MinX)*scale),
            (float)(oy+(bounds.MaxY-y)*scale));
        using var cutPen=new Pen(Color.FromArgb(23,89,128),1.7f);
        using var engravePen=new Pen(Color.FromArgb(177,85,134),1.5f);
        using var bendPen=new Pen(Color.FromArgb(145,114,31),1.5f){DashStyle=DashStyle.Dash};
        using var ignoredPen=new Pen(Color.FromArgb(195,201,207),1f);
        foreach(var d in Source.Elements)
        {
            var op=Mapping.TryGetValue(d.Layer,out var value)?value:LayerOperation.Unassigned;
            var pen=op switch
            {
                LayerOperation.Cut=>cutPen,LayerOperation.Engrave=>engravePen,
                LayerOperation.Bend=>bendPen,_=>ignoredPen
            };
            if(d.Kind==ElementKind.Line){g.DrawLine(pen,P(d.X,d.Y),P(d.X2,d.Y2));continue;}
            int steps=d.Kind==ElementKind.Circle?96:Math.Max(3,(int)Math.Ceiling(Math.Abs(d.SweepDegrees)/4));
            double start=d.Kind==ElementKind.Circle?0:d.StartDegrees;
            double sweep=d.Kind==ElementKind.Circle?360:d.SweepDegrees;
            var segments=Enumerable.Range(0,steps+1).Select(i=>
            {
                double a=(start+sweep*i/steps)*Math.PI/180;
                return P(d.X+d.Radius*Math.Cos(a),d.Y+d.Radius*Math.Sin(a));
            }).ToArray();
            g.DrawLines(pen,segments);
        }
        TextRenderer.DrawText(g,$"Предпросмотр · {bounds.Width:0.#} × {bounds.Height:0.#} мм",Font,
            new Rectangle(5,5,Width-10,24),Color.FromArgb(71,86,102));
        TextRenderer.DrawText(g,"Синий — рез · розовый — гравировка · жёлтый — гиб",
            new Font("Segoe UI",9),new Rectangle(5,Height-28,Width-10,24),Color.FromArgb(71,86,102));
    }
}

