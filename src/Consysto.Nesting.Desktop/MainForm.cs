using Consysto.Nesting.Core;
using Consysto.FlatPattern.Geometry;
using System.Drawing.Drawing2D;

namespace Consysto.Nesting.Desktop;

internal sealed class MainForm:Form
{
    readonly List<PartDefinition> parts=new();
    readonly List<Dictionary<string,LayerOperation>> layerMaps=new();
    readonly ListBox items=new(){Dock=DockStyle.Fill,BorderStyle=BorderStyle.None};
    readonly ListBox cad=new(){Dock=DockStyle.Fill,BorderStyle=BorderStyle.None};
    readonly NumericUpDown width=Number(3000,100,10000),height=Number(1500,100,10000),gap=Number(8,0,500),margin=Number(10,0,500),qty=Number(1,1,10000);
    readonly LayoutPreview preview=new(){Dock=DockStyle.Fill,BackColor=Color.White};
    readonly Label status=new(){Dock=DockStyle.Fill,ForeColor=Color.FromArgb(78,98,110)};
    readonly Button export=new(){Text="Экспорт DXF",Enabled=false,AutoSize=true};
    NestingResult? result;
    int currentSheet;
    static NumericUpDown Number(int start,int low,int high)=>new(){Minimum=low,Maximum=high,Value=start,Width=90};
    static Button Button(string text,Action onClick)
    {
        var b=new Button{Text=text,AutoSize=true,Height=36,FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(45,105,137),ForeColor=Color.White,Margin=new Padding(2,2,8,2)};
        b.Click+=(_,_)=>onClick();return b;
    }
    public MainForm()
    {
        Text="Consysto Nesting 0.1.1 — настройка слоёв";Size=new Size(1250,800);MinimumSize=new Size(920,600);
        Font=new Font("Segoe UI",10);BackColor=Color.FromArgb(240,245,248);
        var page=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=3,Padding=new Padding(15)};
        page.RowStyles.Add(new RowStyle(SizeType.Absolute,75));page.RowStyles.Add(new RowStyle(SizeType.Percent,100));page.RowStyles.Add(new RowStyle(SizeType.Absolute,35));Controls.Add(page);
        page.Controls.Add(new Label{Text="CONSYSTO   /   NESTING\nDXF · автономный раскрой · обнаружение CAD",Dock=DockStyle.Fill,Font=new Font("Segoe UI Semibold",17),ForeColor=Color.FromArgb(35,67,90)},0,0);
        var split=new SplitContainer{Dock=DockStyle.Fill};page.Controls.Add(split,0,1);
        Shown+=(_,_)=>{
            int available=split.ClientSize.Width-split.SplitterWidth;
            if(available>=700){
                split.Panel1MinSize=300;split.Panel2MinSize=360;
                split.SplitterDistance=Math.Clamp(400,300,available-360);
            }
        };
        var left=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=5,Padding=new Padding(0,0,12,0)};
        left.RowStyles.Add(new RowStyle(SizeType.Absolute,45));left.RowStyles.Add(new RowStyle(SizeType.Percent,55));left.RowStyles.Add(new RowStyle(SizeType.Absolute,40));left.RowStyles.Add(new RowStyle(SizeType.Absolute,110));left.RowStyles.Add(new RowStyle(SizeType.Percent,45));split.Panel1.Controls.Add(left);
        var commands=new FlowLayoutPanel{Dock=DockStyle.Fill};commands.Controls.Add(Button("Добавить DXF",ImportDialog));
        commands.Controls.Add(Button("Слои...",EditLayers));
        commands.Controls.Add(Button("Очистить",()=>{parts.Clear();layerMaps.Clear();result=null;UpdateList();UpdateView();}));left.Controls.Add(commands,0,0);
        left.Controls.Add(items,0,1);
        var countRow=new FlowLayoutPanel{Dock=DockStyle.Fill};countRow.Controls.Add(new Label{Text="Количество выбранной детали:",AutoSize=true,Margin=new Padding(1,8,6,0)});countRow.Controls.Add(qty);left.Controls.Add(countRow,0,2);
        qty.ValueChanged+=(_,_)=>{if(items.SelectedIndex<0)return;int i=items.SelectedIndex;parts[i]=parts[i] with {Quantity=(int)qty.Value};result=null;UpdateList(i);UpdateView();};
        items.SelectedIndexChanged+=(_,_)=>{if(items.SelectedIndex>=0)qty.Value=Math.Clamp(parts[items.SelectedIndex].Quantity,1,10000);};
        var paramsPanel=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=true};
        void Field(string label,NumericUpDown box){var p=new FlowLayoutPanel{FlowDirection=FlowDirection.TopDown,Width=100,Height=77};p.Controls.Add(new Label{Text=label,AutoSize=true,Font=new Font("Segoe UI",9)});p.Controls.Add(box);paramsPanel.Controls.Add(p);}
        Field("Лист X, мм",width);Field("Лист Y, мм",height);Field("Зазор, мм",gap);Field("Отступ, мм",margin);left.Controls.Add(paramsPanel,0,3);
        var cadArea=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=2,BackColor=Color.White,Padding=new Padding(8)};cadArea.RowStyles.Add(new RowStyle(SizeType.Absolute,35));cadArea.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        cadArea.Controls.Add(new Label{Text="Обнаруженные CAD (без запуска)",Dock=DockStyle.Fill,Font=new Font("Segoe UI Semibold",10)},0,0);cadArea.Controls.Add(cad,0,1);left.Controls.Add(cadArea,0,4);
        foreach(var c in CadDiscovery.Scan()){cad.Items.Add(c.Vendor+": "+c.Status);foreach(var s in c.InstalledProducts.Take(1))cad.Items.Add("    "+s);}
        var right=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=3};right.RowStyles.Add(new RowStyle(SizeType.Absolute,48));right.RowStyles.Add(new RowStyle(SizeType.Percent,100));right.RowStyles.Add(new RowStyle(SizeType.Absolute,45));split.Panel2.Controls.Add(right);
        var tools=new FlowLayoutPanel{Dock=DockStyle.Fill};tools.Controls.Add(Button("Рассчитать",Calculate));export.Click+=(_,_)=>Export();tools.Controls.Add(export);right.Controls.Add(tools,0,0);
        right.Controls.Add(preview,0,1);
        var nav=new FlowLayoutPanel{Dock=DockStyle.Fill};nav.Controls.Add(Button("◀",()=>{currentSheet=Math.Max(0,currentSheet-1);UpdateView();}));nav.Controls.Add(Button("▶",()=>{currentSheet=Math.Min((result?.Sheets.Count??1)-1,currentSheet+1);UpdateView();}));right.Controls.Add(nav,0,2);
        status.Text="При импорте назначьте слои: рез / гравировка / линии гиба / игнорировать. Слой 0 требует решения.";page.Controls.Add(status,0,2);
        AllowDrop=true;DragEnter+=(_,e)=>e.Effect=e.Data?.GetDataPresent(DataFormats.FileDrop)==true?DragDropEffects.Copy:DragDropEffects.None;
        DragDrop+=(_,e)=>{if(e.Data?.GetData(DataFormats.FileDrop) is string[] files)ImportFiles(files);};
    }
    void ImportDialog()
    {
        using var dlg=new OpenFileDialog{Filter="DXF (*.dxf)|*.dxf",Multiselect=true,Title="Импорт деталей"};
        if(dlg.ShowDialog(this)==DialogResult.OK)ImportFiles(dlg.FileNames);
    }
    void ImportFiles(IEnumerable<string> paths)
    {
        var errors=new List<string>();int added=0;
        Dictionary<string,LayerOperation>? sharedMappings=null;
        foreach(var file in paths)
        {
            try
            {
                var inspection=DxfLayerMapping.Inspect(file);
                Dictionary<string,LayerOperation> layerMap;
                if(sharedMappings!=null && inspection.Layers.Count==sharedMappings.Count &&
                   inspection.Layers.All(x=>sharedMappings.ContainsKey(x.Name)))
                    layerMap=new Dictionary<string,LayerOperation>(sharedMappings,StringComparer.OrdinalIgnoreCase);
                else
                {
                    using var mappingForm=new LayerMappingForm(inspection);
                    if(mappingForm.ShowDialog(this)!=DialogResult.OK)continue;
                    layerMap=new Dictionary<string,LayerOperation>(mappingForm.Assignments,StringComparer.OrdinalIgnoreCase);
                    if(mappingForm.ApplyForBatch)
                        sharedMappings=new Dictionary<string,LayerOperation>(layerMap,StringComparer.OrdinalIgnoreCase);
                }
                parts.Add(DxfLayerMapping.Build(inspection,1,layerMap));
                layerMaps.Add(layerMap);added++;
            }
            catch(Exception ex){errors.Add(Path.GetFileName(file)+": "+ex.Message);}
        }
        result=null;UpdateList();UpdateView();status.Text=$"Импортировано: {added}. Всего: {parts.Count}.";
        if(errors.Count>0)MessageBox.Show(this,string.Join("\n",errors.Take(8)),"Отклонённые файлы",MessageBoxButtons.OK,MessageBoxIcon.Warning);
    }
    void EditLayers()
    {
        int index=items.SelectedIndex;
        if(index<0||index>=parts.Count){MessageBox.Show(this,"Выберите деталь в списке.");return;}
        try
        {
            var inspection=DxfLayerMapping.Inspect(parts[index].SourcePath);
            using var dialog=new LayerMappingForm(inspection,layerMaps[index]);
            if(dialog.ShowDialog(this)!=DialogResult.OK)return;
            var map=new Dictionary<string,LayerOperation>(dialog.Assignments,StringComparer.OrdinalIgnoreCase);
            var old=parts[index];
            var newer=DxfLayerMapping.Build(inspection,old.Quantity,map);
            parts[index]=newer with {Material=old.Material,ThicknessMm=old.ThicknessMm};
            layerMaps[index]=map;result=null;UpdateList(index);UpdateView();
            status.Text=$"Для {old.Name} назначены операции исходным слоям.";
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Слои DXF",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }
    void UpdateList(int selected=-1)
    {
        items.Items.Clear();foreach(var p in parts)items.Items.Add($"{p.Name}   ·   {p.Bounds.Width:0.#} × {p.Bounds.Height:0.#} мм   ·   {p.Quantity} шт.");
        if(selected>=0&&selected<parts.Count)items.SelectedIndex=selected;
    }
    void Calculate()
    {
        try
        {
            result=ShelfNesting.Place(parts,new((double)width.Value,(double)height.Value,(double)gap.Value,(double)margin.Value));
            currentSheet=0;UpdateView();status.Text=$"{result.TotalCount} деталей, {result.Sheets.Count} листов. Алгоритм: размещение по габаритам, без поворота.";
        }
        catch(Exception ex){result=null;UpdateView();MessageBox.Show(this,ex.Message,"Не удалось разместить",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
    void UpdateView(){preview.Data=result;preview.Sheet=currentSheet;preview.Invalidate();export.Enabled=result!=null;}
    void Export()
    {
        if(result==null)return;
        using var dlg=new FolderBrowserDialog{Description="Папка для карт раскроя DXF"};
        if(dlg.ShowDialog(this)!=DialogResult.OK)return;
        int count=0;
        try
        {
            var stamp=DateTime.Now.ToString("yyyyMMdd_HHmmss");
            foreach(var sheet in result.Sheets)
            {
                string target=Path.Combine(dlg.SelectedPath,$"ConsystoNest_{stamp}_{sheet.Index+1:000}.dxf");
                DxfSheetWriter.Export(result,sheet.Index,target);count++;
            }
            status.Text=$"Экспортировано {count} листов (CUT + ENGRAVE). Гибы и исключённые слои не экспортируются; контроль CAM обязателен.";
        }
        catch(Exception ex){MessageBox.Show(this,$"Готовых листов: {count}. Ошибка: "+ex.Message,"Экспорт",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
}

internal sealed class LayoutPreview:Panel
{
    public NestingResult? Data {get;set;}
    public int Sheet {get;set;}
    public LayoutPreview(){DoubleBuffered=true;}
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;g.Clear(Color.White);
        if(Data==null){TextRenderer.DrawText(g,"Перетащите DXF и выполните раскладку",new Font("Segoe UI",13),ClientRectangle,Color.Gray,TextFormatFlags.VerticalCenter|TextFormatFlags.HorizontalCenter);return;}
        var o=Data.Options;
        double scale=Math.Min((Width-50)/o.SheetWidthMm,(Height-70)/o.SheetHeightMm);
        if(scale<=0)return;
        double x0=(Width-o.SheetWidthMm*scale)/2,y0=(Height-o.SheetHeightMm*scale)/2;
        var rect=new RectangleF((float)x0,(float)y0,(float)(o.SheetWidthMm*scale),(float)(o.SheetHeightMm*scale));
        g.FillRectangle(Brushes.Gainsboro,rect);g.DrawRectangle(Pens.DarkSlateGray,rect.X,rect.Y,rect.Width,rect.Height);
        using var fill=new SolidBrush(Color.FromArgb(180,167,201,215));
        using var pen=new Pen(Color.FromArgb(31,79,101),1.2f);
        foreach(var s in Data.Sheets[Sheet].Placements)
        {
            var p=s.Part;
            g.FillRectangle(fill,(float)(x0+s.OriginX*scale),(float)(y0+(o.SheetHeightMm-s.OriginY-p.Bounds.Height)*scale),
                (float)(p.Bounds.Width*scale),(float)(p.Bounds.Height*scale));
            PointF Pt(double x,double y)=>new((float)(x0+(x-p.Bounds.MinX+s.OriginX)*scale),
                (float)(y0+(o.SheetHeightMm-y+p.Bounds.MinY-s.OriginY)*scale));
            foreach(var edge in p.Geometry.Elements.Where(a=>a.Layer is "CUT" or "ENGRAVE"))
            {
                using var style=new Pen(edge.Layer=="ENGRAVE"?Color.FromArgb(177,85,134):Color.FromArgb(31,79,101),1.2f);
                if(edge.Kind==ElementKind.Line){g.DrawLine(style,Pt(edge.X,edge.Y),Pt(edge.X2,edge.Y2));continue;}
                var steps=edge.Kind==ElementKind.Circle?72:Math.Max(3,(int)Math.Ceiling(Math.Abs(edge.SweepDegrees)/5));
                double start=edge.Kind==ElementKind.Circle?0:edge.StartDegrees,sweep=edge.Kind==ElementKind.Circle?360:edge.SweepDegrees;
                var points=Enumerable.Range(0,steps+1).Select(i=>
                {double angle=(start+sweep*i/steps)*Math.PI/180;return Pt(edge.X+edge.Radius*Math.Cos(angle),edge.Y+edge.Radius*Math.Sin(angle));}).ToArray();
                g.DrawLines(style,points);
            }
        }
        g.DrawString($"Лист {Sheet+1} / {Data.Sheets.Count}  ·  {o.SheetWidthMm:0} × {o.SheetHeightMm:0} мм",Font,Brushes.DarkSlateGray,8,8);
    }
}






