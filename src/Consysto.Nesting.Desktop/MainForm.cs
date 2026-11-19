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
    readonly LayoutEditorView preview=new(){Dock=DockStyle.Fill,BackColor=Color.White};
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
        Text="Consysto Nesting 0.1.2 — ручная раскладка";Size=new Size(1250,800);MinimumSize=new Size(920,600);
        Font=new Font("Segoe UI",10);BackColor=Color.FromArgb(240,245,248);KeyPreview=true;
        KeyDown+=MainFormKeyDown;
        preview.Notify=message=>status.Text=message;
        preview.Changed=()=>{currentSheet=preview.Sheet;export.Enabled=result!=null&&LayoutSafety.ValidateAll(result,out _);};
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
        commands.Controls.Add(Button("Очистить",()=>{parts.Clear();layerMaps.Clear();result=null;preview.ClearHistory();UpdateList();UpdateView();}));left.Controls.Add(commands,0,0);
        left.Controls.Add(items,0,1);
        var countRow=new FlowLayoutPanel{Dock=DockStyle.Fill};countRow.Controls.Add(new Label{Text="Количество выбранной детали:",AutoSize=true,Margin=new Padding(1,8,6,0)});countRow.Controls.Add(qty);left.Controls.Add(countRow,0,2);
        qty.ValueChanged+=(_,_)=>{if(items.SelectedIndex<0)return;int i=items.SelectedIndex;parts[i]=parts[i] with {Quantity=(int)qty.Value};result=null;UpdateList(i);UpdateView();};
        items.SelectedIndexChanged+=(_,_)=>{if(items.SelectedIndex>=0)qty.Value=Math.Clamp(parts[items.SelectedIndex].Quantity,1,10000);};
        var paramsPanel=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=true};
        void Field(string label,NumericUpDown box){var p=new FlowLayoutPanel{FlowDirection=FlowDirection.TopDown,Width=100,Height=77};p.Controls.Add(new Label{Text=label,AutoSize=true,Font=new Font("Segoe UI",9)});p.Controls.Add(box);paramsPanel.Controls.Add(p);}
        Field("Лист X, мм",width);Field("Лист Y, мм",height);Field("Зазор, мм",gap);Field("Отступ, мм",margin);left.Controls.Add(paramsPanel,0,3);
        foreach(var n in new[]{width,height,gap,margin})n.ValueChanged+=(_,_)=>{if(result!=null){result=null;preview.ClearHistory();UpdateView();status.Text="Параметры листа изменены — пересчитайте раскладку.";}};
        var cadArea=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=2,BackColor=Color.White,Padding=new Padding(8)};cadArea.RowStyles.Add(new RowStyle(SizeType.Absolute,35));cadArea.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        cadArea.Controls.Add(new Label{Text="Обнаруженные CAD (без запуска)",Dock=DockStyle.Fill,Font=new Font("Segoe UI Semibold",10)},0,0);cadArea.Controls.Add(cad,0,1);left.Controls.Add(cadArea,0,4);
        foreach(var c in CadDiscovery.Scan()){cad.Items.Add(c.Vendor+": "+c.Status);foreach(var s in c.InstalledProducts.Take(1))cad.Items.Add("    "+s);}
        var right=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=3};right.RowStyles.Add(new RowStyle(SizeType.Absolute,48));right.RowStyles.Add(new RowStyle(SizeType.Percent,100));right.RowStyles.Add(new RowStyle(SizeType.Absolute,45));split.Panel2.Controls.Add(right);
        var tools=new FlowLayoutPanel{Dock=DockStyle.Fill};tools.Controls.Add(Button("Рассчитать",Calculate));
        tools.Controls.Add(Button("↶ 15°",()=>preview.RotateSelected(15)));
        tools.Controls.Add(Button("15° ↷",()=>preview.RotateSelected(-15)));
        tools.Controls.Add(Button("90° ↷",()=>preview.RotateSelected(-90)));
        export.Click+=(_,_)=>Export();tools.Controls.Add(export);right.Controls.Add(tools,0,0);
        right.Controls.Add(preview,0,1);
        var nav=new FlowLayoutPanel{Dock=DockStyle.Fill};nav.Controls.Add(Button("◀",()=>{currentSheet=Math.Max(0,currentSheet-1);UpdateView();}));nav.Controls.Add(Button("▶",()=>{currentSheet=Math.Min((result?.Sheets.Count??1)-1,currentSheet+1);UpdateView();}));
        nav.Controls.Add(new Label{Text="Тяните · колесо: поворот · Ctrl+колесо: масштаб · средняя: панорама · Ctrl+Z: отмена",AutoSize=true,Margin=new Padding(12,10,0,0),Font=new Font("Segoe UI",9)});nav.Controls.Add(Button("PNG",SavePreview));right.Controls.Add(nav,0,2);
        status.Text="При импорте назначьте слои: рез / гравировка / линии гиба / игнорировать. Слой 0 требует решения.";page.Controls.Add(status,0,2);
        AllowDrop=true;DragEnter+=(_,e)=>e.Effect=e.Data?.GetDataPresent(DataFormats.FileDrop)==true?DragDropEffects.Copy:DragDropEffects.None;
        DragDrop+=(_,e)=>{if(e.Data?.GetData(DataFormats.FileDrop) is string[] files)ImportFiles(files);};
    }
    private void MainFormKeyDown(object? sender,KeyEventArgs e)
    {
        if(!preview.ContainsFocus)return;
        if(e.Control&&e.KeyCode==Keys.Z){preview.Undo();e.Handled=true;e.SuppressKeyPress=true;return;}
        if(e.KeyCode is Keys.Q or Keys.E)
        {
            preview.RotateSelected((e.KeyCode==Keys.Q?1:-1)*(e.Shift?1:15));
            e.Handled=true;e.SuppressKeyPress=true;return;
        }
        double delta=e.Shift?0.1:1;
        bool moved=e.KeyCode switch
        {
            Keys.Left=>preview.MoveSelected(-delta,0),
            Keys.Right=>preview.MoveSelected(delta,0),
            Keys.Up=>preview.MoveSelected(0,delta),
            Keys.Down=>preview.MoveSelected(0,-delta),
            _=>false
        };
        if(moved||e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
        {e.Handled=true;e.SuppressKeyPress=true;}
    }    void ImportDialog()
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
        result=null;preview.ClearHistory();UpdateList();UpdateView();status.Text=$"Импортировано: {added}. Всего: {parts.Count}.";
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
            layerMaps[index]=map;result=null;preview.ClearHistory();UpdateList(index);UpdateView();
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
            currentSheet=0;preview.ClearHistory();UpdateView();status.Text=$"{result.TotalCount} деталей, {result.Sheets.Count} листов. Алгоритм: размещение по габаритам, без поворота.";
        }
        catch(Exception ex){result=null;preview.ClearHistory();UpdateView();MessageBox.Show(this,ex.Message,"Не удалось разместить",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
    void UpdateView(){preview.Data=result;preview.Sheet=currentSheet;preview.ResetSelection();preview.Invalidate();export.Enabled=result!=null&&LayoutSafety.ValidateAll(result,out _);}
    void SavePreview()
    {
        if(result==null)return;
        using var dlg=new SaveFileDialog{
            Title="Сохранить изображение раскладки",
            Filter="Изображение PNG (*.png)|*.png",
            DefaultExt="png",AddExtension=true,
            FileName=$"ConsystoNest_sheet_{currentSheet+1:000}.png"
        };
        if(dlg.ShowDialog(this)!=DialogResult.OK)return;
        try
        {
            using var image=new Bitmap(Math.Max(preview.Width,1),Math.Max(preview.Height,1));
            preview.DrawToBitmap(image,new Rectangle(0,0,image.Width,image.Height));
            image.Save(dlg.FileName,System.Drawing.Imaging.ImageFormat.Png);
            status.Text="Снимок раскладки сохранён: "+dlg.FileName;
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Ошибка сохранения PNG",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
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





