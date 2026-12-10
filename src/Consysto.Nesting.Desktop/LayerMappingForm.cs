using Consysto.Nesting.Core;
using Consysto.FlatPattern.Geometry;
using System.Drawing.Drawing2D;

namespace Consysto.Nesting.Desktop;

/// <summary>One explicit process assignment per source layer. Layer 0 has no assumed meaning.</summary>
internal sealed class LayerMappingForm:Form
{
    private static string[] OpNames() => AppLoc.IsEnglish
        ? new[] { "Unassigned", "Cut", "Engrave", "Bend Line", "Ignore" }
        : new[] { "Не назначено", "Рез", "Гравировка", "Линия гиба", "Игнорировать" };
    private readonly string[] opNames = OpNames();
    private readonly DxfLayerInspection source;
    private readonly DataGridView grid=new(){Dock=DockStyle.Fill,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,
        BackgroundColor=Color.White,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,
        MultiSelect=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect};
    private readonly LayerSourcePreview preview=new(){Dock=DockStyle.Fill,BackColor=Color.White};
    private readonly Label summary=new(){AutoSize=true,ForeColor=Color.FromArgb(85,97,108)};
    private readonly CheckBox applyForBatch=new(){Text=AppLoc.T("Применить к другим DXF с таким же набором слоёв в этой загрузке","Apply to other DXFs with the same layers in this batch"),AutoSize=true};
    private readonly double stitchToleranceMm;
    private readonly bool softImport;
    public bool ApplyForBatch=>applyForBatch.Checked;
    public IReadOnlyDictionary<string,LayerOperation> Assignments=>Values();
    public LayerMappingForm(DxfLayerInspection inspection,IReadOnlyDictionary<string,LayerOperation>? initial=null,double stitchToleranceMm=DxfLayerMapping.DefaultMicroGapStitchMm,bool softImport=false)
    {
        source=inspection;
        this.stitchToleranceMm=stitchToleranceMm;
        this.softImport=softImport;
        Text=AppLoc.T("Назначение технологических операций по слоям","Assign DXF Layer Operations");
        StartPosition=FormStartPosition.CenterParent;ShowInTaskbar=false;
        MinimumSize=new Size(800,490);Size=new Size(1020,610);
        Font=new Font("Segoe UI",10);BackColor=Color.FromArgb(242,246,249);
        var root=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=4,Padding=new Padding(16)};
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,86));
        root.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,75));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,52));Controls.Add(root);
        root.Controls.Add(new Label{
            Text=AppLoc.T(
                $"Файл: {Path.GetFileName(source.Path)}\nНазначьте операцию каждому исходному слою. Слой «0» не имеет заранее заданного назначения.",
                $"File: {Path.GetFileName(source.Path)}\nAssign an operation to each source layer. Layer \"0\" has no assumed default."),
            Dock=DockStyle.Fill,AutoEllipsis=true,ForeColor=Color.FromArgb(37,62,77),
            Font=new Font("Segoe UI",10.2f)},0,0);
        var splitter=new SplitContainer{Dock=DockStyle.Fill};root.Controls.Add(splitter,0,1);
        Shown+=(_,_)=>{var usable=splitter.ClientSize.Width-splitter.SplitterWidth;
            if(usable>=560){splitter.Panel1MinSize=260;splitter.Panel2MinSize=260;
                splitter.SplitterDistance=Math.Clamp((int)(usable*.47),260,usable-260);}};
        splitter.Panel1.Controls.Add(grid);
        grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Layer",HeaderText=AppLoc.T("Слой DXF","DXF Layer"),ReadOnly=true,FillWeight=38});
        grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Count",HeaderText=AppLoc.T("Объекты","Entities"),ReadOnly=true,FillWeight=20});
        var column=new DataGridViewComboBoxColumn{Name="Operation",HeaderText=AppLoc.T("Операция","Operation"),FillWeight=42,FlatStyle=FlatStyle.Flat};
        column.Items.AddRange(opNames.Cast<object>().ToArray());grid.Columns.Add(column);
        foreach(var layer in source.Layers)
        {
            var operation=initial?.TryGetValue(layer.Name,out var previous)==true?previous:layer.Suggested;
            grid.Rows.Add(layer.Name,layer.ElementCount,opNames[(int)operation]);
        }
        grid.CurrentCellDirtyStateChanged+=(_,_)=>{if(grid.IsCurrentCellDirty)grid.CommitEdit(DataGridViewDataErrorContexts.Commit);};
        grid.CellValueChanged+=(_,_)=>RefreshMapping();
        grid.DataError+=(_,e)=>{e.ThrowException=false;};
        preview.Source=source.Source;splitter.Panel2.Controls.Add(preview);
        var bottom=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false};
        bottom.Controls.Add(summary);bottom.Controls.Add(applyForBatch);
        root.Controls.Add(bottom,0,2);
        var controls=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};
        var accept=new Button{Text=AppLoc.T("Применить и импортировать","Apply & Import"),AutoSize=true,Height=36,BackColor=Color.FromArgb(45,105,137),ForeColor=Color.White,FlatStyle=FlatStyle.Flat};
        accept.Click+=(_,_)=>Apply();
        var cancel=new Button{Text=AppLoc.T("Отмена","Cancel"),AutoSize=true,Height=36,DialogResult=DialogResult.Cancel};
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
            int index=Array.IndexOf(opNames,displayed);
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
        summary.Text=AppLoc.T(
            $"Рез: {cut}  |  Гравировка: {engrave}  |  Линии гиба: {bend}  |  Исключено: {ignored}  |  Без назначения: {missing}\nDXF экспорта: CUT + ENGRAVE. Гибы и исключённые слои в экспорт не входят.",
            $"Cut: {cut}  |  Engrave: {engrave}  |  Bend: {bend}  |  Ignored: {ignored}  |  Unassigned: {missing}\nDXF export: CUT + ENGRAVE. Bend and ignored layers are omitted.");
    }
    private void Apply()
    {
        grid.EndEdit();var values=Values();
        var missing=values.Where(x=>x.Value==LayerOperation.Unassigned).Select(x=>x.Key).ToArray();
        if(missing.Length>0){MessageBox.Show(this,AppLoc.T("Не назначены операции слоям: ","Layers without an assigned operation: ")+string.Join(", ",missing),AppLoc.T("Не все слои определены","Unassigned Layers"),MessageBoxButtons.OK,MessageBoxIcon.Warning);return;}
        if(!values.Values.Contains(LayerOperation.Cut))
        {MessageBox.Show(this,AppLoc.T("Нужен хотя бы один слой резки.","At least one CUT layer is required."),AppLoc.T("Отсутствует резка","No CUT Layer"),MessageBoxButtons.OK,MessageBoxIcon.Warning);return;}
        try{MainForm.BuildPartForImport(source,1,values,stitchToleranceMm,out _,softImport);DialogResult=DialogResult.OK;Close();}
        catch(Exception ex){MessageBox.Show(this,ex.Message,AppLoc.T("Проверка назначений","Layer Mapping Validation"),MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }
}

internal sealed class LayerSourcePreview:Panel
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public DxfDrawing? Source {get;set;}
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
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
        TextRenderer.DrawText(g,AppLoc.T($"Предпросмотр · {bounds.Width:0.#} × {bounds.Height:0.#} мм",$"Preview · {bounds.Width:0.#} × {bounds.Height:0.#} mm"),Font,
            new Rectangle(5,5,Width-10,24),Color.FromArgb(71,86,102));
        TextRenderer.DrawText(g,AppLoc.T("Синий — рез · розовый — гравировка · жёлтый — гиб","Blue — Cut · Pink — Engrave · Amber — Bend"),
            new Font("Segoe UI",9),new Rectangle(5,Height-28,Width-10,24),Color.FromArgb(71,86,102));
    }
}

