using Consysto.Nesting.Core;
using Consysto.Nesting.Ipc;
using Consysto.FlatPattern.Geometry;
using System.Drawing.Drawing2D;
using System.Text.Json;

namespace Consysto.Nesting.Desktop;

internal sealed class MainForm:Form
{
    readonly LayoutWorkspace workspace=new();
    readonly LayoutSession session;
    readonly List<PartDefinition> parts;
    readonly List<Dictionary<string,LayerOperation>> layerMaps;
    readonly ListBox items=new(){Dock=DockStyle.Fill,BorderStyle=BorderStyle.None};
    readonly ListBox cad=new(){Dock=DockStyle.Fill,BorderStyle=BorderStyle.None};
    readonly NumericUpDown width=Number(3000,100,10000),height=Number(1500,100,10000),gap=Number(8,0,500),margin=Number(10,0,500),qty=Number(1,1,10000);
    readonly LayoutEditorView preview=new(){Dock=DockStyle.Fill,BackColor=Color.White};
    readonly Label status=new(){Dock=DockStyle.Fill,ForeColor=Color.FromArgb(78,98,110)};
    readonly Button export=new(){Text="Экспорт DXF",Enabled=false,AutoSize=true};
    readonly Button optimizationButton=new(){Text="Оптимизировать",AutoSize=true,Height=36,FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(25,117,94),ForeColor=Color.White};
    readonly Button stopButton=new(){Text="Стоп",AutoSize=true,Height=36,Enabled=false};
    readonly ComboBox angleSelector=new(){Width=77,DropDownStyle=ComboBoxStyle.DropDownList};
    readonly ComboBox effortSelector=new(){Width=110,DropDownStyle=ComboBoxStyle.DropDownList};
    readonly List<Control> busyControls=new();
    readonly CheckBox autoMirrorCheckbox=new(){Text="Зеркало разрешено для этой детали в авторасчёте",AutoSize=true,Enabled=false};
    bool syncingPartControls;
    CancellationTokenSource? activeOptimization;
    NestingIpcServer? ipc;
    NestingRouter? router;
    Panel? proposalBar;
    Label? proposalLabel;
    RowStyle? proposalRow;
    private NestingResult? result=>session.Layout;
    int currentSheet;
    static NumericUpDown Number(int start,int low,int high)=>new(){Minimum=low,Maximum=high,Value=start,Width=90};
    static Button Button(string text,Action onClick)
    {
        var b=new Button{Text=text,AutoSize=true,Height=36,FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(45,105,137),ForeColor=Color.White,Margin=new Padding(2,2,8,2)};
        b.Click+=(_,_)=>onClick();return b;
    }
    public MainForm()
    {
        session=workspace.Session;
        parts=session.Parts;layerMaps=session.LayerMaps;
        router=new NestingRouter(workspace,"Consysto Nesting",VersionText);
        workspace.ProposalChanged+=()=>
        {
            if(IsDisposed)return;
            if(InvokeRequired)BeginInvoke(ShowProposalState);
            else ShowProposalState();
        };
        Text="Consysto Nesting 0.1.11 — групповая контурная раскладка";Size=new Size(1250,800);MinimumSize=new Size(920,600);
        Font=new Font("Segoe UI",10);BackColor=Color.FromArgb(240,245,248);KeyPreview=true;
        KeyDown+=MainFormKeyDown;
        FormClosing+=(_,_)=>{activeOptimization?.Cancel();_=ipc?.DisposeAsync();};
        preview.Notify=message=>status.Text=message;
        preview.SourceParts=parts;preview.SourceMappings=layerMaps;preview.Session=session;
        preview.Changed=()=>
        {
            currentSheet=preview.Sheet;
            if(items.Items.Count!=parts.Count)UpdateList();
            export.Enabled=CanExport();
        };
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
            StartIpc();
        };
        var left=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=5,Padding=new Padding(0,0,12,0)};
        left.RowStyles.Add(new RowStyle(SizeType.Absolute,45));left.RowStyles.Add(new RowStyle(SizeType.Percent,55));left.RowStyles.Add(new RowStyle(SizeType.Absolute,68));left.RowStyles.Add(new RowStyle(SizeType.Absolute,110));left.RowStyles.Add(new RowStyle(SizeType.Percent,45));split.Panel1.Controls.Add(left);
        var commands=new FlowLayoutPanel{Dock=DockStyle.Fill};commands.Controls.Add(Button("Добавить DXF",ImportDialog));
        commands.Controls.Add(Button("Слои...",EditLayers));
        var projectMenu=new ContextMenuStrip();
        projectMenu.Items.Add("Открыть проект...",null,(_,_)=>OpenProject());
        projectMenu.Items.Add("Сохранить проект...",null,(_,_)=>SaveProject());
        projectMenu.Items.Add(new ToolStripSeparator());
        projectMenu.Items.Add("Очистить всё",null,(_,_)=>{session.ClearAll("Очистить всё");
            preview.ClearHistory();UpdateList();UpdateView();});
        var projectButton=Button("Проект ▾",()=>{});
        projectButton.Click+=(_,_)=>projectMenu.Show(projectButton,0,projectButton.Height);
        commands.Controls.Add(projectButton);
        left.Controls.Add(commands,0,0);
        left.Controls.Add(items,0,1);
        var countRow=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=true};
        countRow.Controls.Add(new Label{Text="Количество выбранной детали:",
            AutoSize=true,Margin=new Padding(1,8,6,0)});
        countRow.Controls.Add(qty);
        countRow.SetFlowBreak(qty,true);
        countRow.Controls.Add(autoMirrorCheckbox);
        left.Controls.Add(countRow,0,2);
        var mirrorTip=new ToolTip();
        mirrorTip.SetToolTip(autoMirrorCheckbox,
            "Разрешает программе зеркалировать только эту деталь. "+
            "Проверьте лицевую сторону, гибку, маркировку и направление проката.");
        qty.ValueChanged+=(_,_)=>
        {
            if(syncingPartControls||items.SelectedIndex<0)return;
            int i=items.SelectedIndex;
            parts[i]=parts[i] with {Quantity=(int)qty.Value};
            session.ClearLayout("quantity",$"Количество «{parts[i].Name}»: {qty.Value}");
            preview.ClearHistory();UpdateList(i);UpdateView();
        };
        items.SelectedIndexChanged+=(_,_)=>
        {
            if(items.SelectedIndex<0)return;
            syncingPartControls=true;
            try
            {
                var part=parts[items.SelectedIndex];
                qty.Value=Math.Clamp(part.Quantity,1,10000);
                autoMirrorCheckbox.Checked=part.AllowAutoMirror;
            }
            finally{syncingPartControls=false;}
        };
        autoMirrorCheckbox.CheckedChanged+=(_,_)=>
        {
            if(syncingPartControls||items.SelectedIndex<0)return;
            int index=items.SelectedIndex;
            var old=parts[index];
            if(old.AllowAutoMirror==autoMirrorCheckbox.Checked)return;
            var stamp=session.Stamp();
            var updated=old with {AllowAutoMirror=autoMirrorCheckbox.Checked};
            parts[index]=updated;
            var changedIds=new List<Guid>();
            if(result!=null)
            {
                foreach(var sheet in result.Sheets)
                for(int j=0;j<sheet.Placements.Count;j++)
                    if(ReferenceEquals(sheet.Placements[j].Part,old))
                    {
                        changedIds.Add(sheet.Placements[j].Id);
                        sheet.Placements[j]=sheet.Placements[j] with{Part=updated};
                    }
                preview.ClearHistory();UpdateView();
                session.RecordChange("mirror-permission",
                    $"Зеркало для «{updated.Name}»: "+
                    (updated.AllowAutoMirror?"разрешено":"запрещено"),changedIds,stamp);
            }
            UpdateList(index);
            status.Text=updated.AllowAutoMirror?
                "Для выбранной детали разрешён зеркальный вариант при оптимизации.":
                "Зеркальный вариант для выбранной детали запрещён.";
        };        var paramsPanel=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=true};
        void Field(string label,NumericUpDown box){var p=new FlowLayoutPanel{FlowDirection=FlowDirection.TopDown,Width=100,Height=77};p.Controls.Add(new Label{Text=label,AutoSize=true,Font=new Font("Segoe UI",9)});p.Controls.Add(box);paramsPanel.Controls.Add(p);}
        Field("Лист X, мм",width);Field("Лист Y, мм",height);Field("Зазор, мм",gap);Field("Отступ, мм",margin);left.Controls.Add(paramsPanel,0,3);
        foreach(var n in new[]{width,height,gap,margin})n.ValueChanged+=(_,_)=>{if(result!=null){session.ClearLayout("sheet-options","Изменены параметры листа");preview.ClearHistory();UpdateView();status.Text="Параметры листа изменены — пересчитайте раскладку.";}};
        var cadArea=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=2,BackColor=Color.White,Padding=new Padding(8)};cadArea.RowStyles.Add(new RowStyle(SizeType.Absolute,35));cadArea.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        cadArea.Controls.Add(new Label{Text="Обнаруженные CAD (без запуска)",Dock=DockStyle.Fill,Font=new Font("Segoe UI Semibold",10)},0,0);cadArea.Controls.Add(cad,0,1);left.Controls.Add(cadArea,0,4);
        foreach(var c in CadDiscovery.Scan()){cad.Items.Add(c.Vendor+": "+c.Status);foreach(var s in c.InstalledProducts.Take(1))cad.Items.Add("    "+s);}
        var right=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=6};
        right.RowStyles.Add(new RowStyle(SizeType.Absolute,47));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute,47));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute,47));
        proposalRow=new RowStyle(SizeType.Absolute,0);
        right.RowStyles.Add(proposalRow);
        right.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute,45));
        split.Panel2.Controls.Add(right);
        angleSelector.Items.AddRange(new object[]{"90°","45°","30°","15°"});
        angleSelector.SelectedIndex=0;
        effortSelector.Items.AddRange(new object[]{"15 секунд","30 секунд","90 секунд"});
        effortSelector.SelectedIndex=1;
        var tips=new ToolTip();
        tips.SetToolTip(optimizationButton,"Геометрический нестинг: NFP, повороты и несколько попыток поиска.");
        tips.SetToolTip(angleSelector,"Шаг перебора поворотов заготовок.");
        tips.SetToolTip(effortSelector,"Ограничение времени поиска: можно остановить раньше.");
        var optimizerBar=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true};
        optimizerBar.Controls.Add(Button("Простая",Calculate));
        optimizationButton.Click+=async (_,_)=>await OptimizeAsync();
        optimizerBar.Controls.Add(optimizationButton);
        stopButton.Click+=(_,_)=>{activeOptimization?.Cancel();status.Text="Остановка оптимизации...";};
        optimizerBar.Controls.Add(stopButton);
        optimizerBar.Controls.Add(angleSelector);
        optimizerBar.Controls.Add(effortSelector);
        right.Controls.Add(optimizerBar,0,0);
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true};
        actions.Controls.Add(Button("↶ 15°",()=>preview.RotateSelected(15)));
        actions.Controls.Add(Button("15° ↷",()=>preview.RotateSelected(-15)));
        actions.Controls.Add(Button("90° ↷",()=>preview.RotateSelected(-90)));
        actions.Controls.Add(Button("Каждую 90°",()=>preview.RotateSelected(-90,true)));
        var mirrorAllowed=new CheckBox
        {
            Text="Зеркало разрешено",AutoSize=true,
            Margin=new Padding(8,10,5,0),
            Checked=false
        };
        actions.Controls.Add(mirrorAllowed);
        actions.Controls.Add(Button("Отразить ↔",()=>
        {
            if(!mirrorAllowed.Checked)
            {
                MessageBox.Show(this,
                    "Зеркалирование меняет деталь. Оно допустимо только при подтверждении "+
                    "лицевой стороны, гибки, гравировки, покрытия и направления проката.",
                    "Технологическое ограничение",MessageBoxButtons.OK,MessageBoxIcon.Information);
                return;
            }
            preview.MirrorSelected();
        }));
        export.Click+=(_,_)=>Export();actions.Controls.Add(export);
        right.Controls.Add(actions,0,1);
        var edit=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true};
        edit.Controls.Add(Button("Выбрать всё",()=>preview.SelectAll()));
        edit.Controls.Add(Button("Копировать",()=>preview.CopySelection()));
        edit.Controls.Add(Button("Вырезать",()=>preview.CutSelection()));
        edit.Controls.Add(Button("Вставить",()=>preview.PasteSelection()));
        var alignment=new ContextMenuStrip();
        foreach(var pair in new[]{
            ("Левые края",LayoutAlignment.Left),("Правые края",LayoutAlignment.Right),
            ("Верхние края",LayoutAlignment.Top),("Нижние края",LayoutAlignment.Bottom),
            ("Центры по X",LayoutAlignment.CenterX),("Центры по Y",LayoutAlignment.CenterY)})
        {
            var mode=pair.Item2;
            alignment.Items.Add(pair.Item1,null,(_,_)=>preview.AlignSelected(mode));
        }
        var alignButton=Button("Выровнять ▾",()=>{});
        alignButton.Click+=(_,_)=>alignment.Show(alignButton,0,alignButton.Height);
        edit.Controls.Add(alignButton);
        var distribution=new ContextMenuStrip();
        distribution.Items.Add("По горизонтали",null,(_,_)=>preview.DistributeSelected(LayoutDistribution.Horizontal));
        distribution.Items.Add("По вертикали",null,(_,_)=>preview.DistributeSelected(LayoutDistribution.Vertical));
        var distributeButton=Button("Интервалы ▾",()=>{});
        distributeButton.Click+=(_,_)=>distribution.Show(distributeButton,0,distributeButton.Height);
        edit.Controls.Add(distributeButton);
        edit.Controls.Add(Button("Вписать лист",()=>preview.FitSheet()));
        edit.Controls.Add(Button("К выделенному",()=>preview.FitSelection()));
        edit.Controls.Add(Button("PNG",SavePreview));
        right.Controls.Add(edit,0,2);
        proposalBar=new Panel{Dock=DockStyle.Fill,Visible=false,
            BackColor=Color.FromArgb(255,244,214),Padding=new Padding(8,4,8,4)};
        proposalLabel=new Label{Dock=DockStyle.Fill,AutoEllipsis=true,
            TextAlign=ContentAlignment.MiddleLeft,ForeColor=Color.FromArgb(90,70,20)};
        var proposalButtons=new FlowLayoutPanel{Dock=DockStyle.Right,
            FlowDirection=FlowDirection.LeftToRight,AutoSize=true,WrapContents=false};
        var applyButton=new Button{Text="Применить",AutoSize=true,Height=30,
            FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(25,117,94),
            ForeColor=Color.White,Margin=new Padding(2,2,6,2)};
        applyButton.Click+=(_,_)=>ApplyProposal();
        var rejectButton=new Button{Text="Отклонить",AutoSize=true,Height=30,
            FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(150,80,70),
            ForeColor=Color.White,Margin=new Padding(2,2,2,2)};
        rejectButton.Click+=(_,_)=>workspace.RejectPending("Оператор отклонил предложение.");
        proposalButtons.Controls.Add(applyButton);
        proposalButtons.Controls.Add(rejectButton);
        proposalBar.Controls.Add(proposalLabel);
        proposalBar.Controls.Add(proposalButtons);
        right.Controls.Add(proposalBar,0,3);
        right.Controls.Add(preview,0,4);
        var nav=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false};
        nav.Controls.Add(Button("◀",()=>{currentSheet=Math.Max(0,currentSheet-1);UpdateView();}));
        nav.Controls.Add(Button("▶",()=>{currentSheet=Math.Min((result?.Sheets.Count??1)-1,currentSheet+1);UpdateView();}));
        nav.Controls.Add(Button("+ Лист",()=>
        {
            if(result!=null)preview.CreateSheet();
        }));
        var transferButton=Button("На лист ▾",()=>{});
        transferButton.Click+=(_,_)=>
        {
            if(result==null||preview.SelectionCount==0)
            {status.Text="Выберите заготовки для переноса.";return;}
            var menu=new ContextMenuStrip();
            menu.Closed+=(_,_)=>menu.Dispose();
            for(int i=0;i<result.Sheets.Count;i++)
            {
                int target=i;
                if(target==currentSheet)continue;
                menu.Items.Add($"Лист {target+1}",null,(_,_)=>preview.TransferSelectionToSheet(target));
            }
            menu.Show(transferButton,0,transferButton.Height);
        };
        nav.Controls.Add(transferButton);
        nav.Controls.Add(new Label{
            Text="Рамка → внутри · рамка ← пересечение · Ctrl+щелчок — добавить · Ctrl+Z — отмена",
            AutoSize=true,Margin=new Padding(10,11,0,0),Font=new Font("Segoe UI",9)
        });
        right.Controls.Add(nav,0,5);
        busyControls.AddRange(new Control[]{commands,items,qty,autoMirrorCheckbox,width,height,gap,margin,angleSelector,effortSelector,preview,edit,nav});
        busyControls.AddRange(actions.Controls.Cast<Control>());
        busyControls.AddRange(optimizerBar.Controls.Cast<Control>().Where(c=>c!=stopButton));
        status.Text="При импорте назначьте слои: рез / гравировка / линии гиба / игнорировать. Слой 0 требует решения.";page.Controls.Add(status,0,2);
        AllowDrop=true;DragEnter+=(_,e)=>e.Effect=e.Data?.GetDataPresent(DataFormats.FileDrop)==true?DragDropEffects.Copy:DragDropEffects.None;
        DragDrop+=(_,e)=>{if(e.Data?.GetData(DataFormats.FileDrop) is string[] files)ImportFiles(files);};
    }
    private bool CanExport()
    {
        return result!=null && !preview.HasPendingCut &&
            result.TotalCount==parts.Sum(p=>p.Quantity) &&
            result.Sheets.Any(sh=>sh.Placements.Count>0) &&
            LayoutSafety.ValidateAll(result,out _);
    }
    private void MainFormKeyDown(object? sender,KeyEventArgs e)
    {
        if(e.Control&&e.KeyCode==Keys.Z && result!=null && !qty.ContainsFocus &&
           !width.ContainsFocus && !height.ContainsFocus && !gap.ContainsFocus && !margin.ContainsFocus)
        {preview.Undo();e.Handled=true;e.SuppressKeyPress=true;return;}
        if(e.Control&&e.KeyCode==Keys.C && preview.SelectionCount>0)
        {preview.CopySelection();e.Handled=true;e.SuppressKeyPress=true;return;}
        if(e.Control&&e.KeyCode==Keys.X && preview.SelectionCount>0)
        {preview.CutSelection();e.Handled=true;e.SuppressKeyPress=true;return;}
        if(e.Control&&e.KeyCode==Keys.V && result!=null)
        {preview.PasteSelection();e.Handled=true;e.SuppressKeyPress=true;return;}
        if(!preview.ContainsFocus)return;
        if(e.Control&&e.KeyCode==Keys.A){preview.SelectAll();e.Handled=true;e.SuppressKeyPress=true;return;}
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
        if(added>0)session.ClearLayout("import",$"Импортировано деталей: {added}");
        preview.ClearHistory();UpdateList();UpdateView();status.Text=$"Импортировано: {added}. Всего: {parts.Count}.";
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
            layerMaps[index]=map;session.ClearLayout("layer-map",$"Назначены слои для «{newer.Name}»");preview.ClearHistory();UpdateList(index);UpdateView();
            status.Text=$"Для {old.Name} назначены операции исходным слоям.";
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Слои DXF",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }
    void UpdateList(int selected=-1)
    {
        items.Items.Clear();foreach(var p in parts)items.Items.Add($"{p.Name}   ·   {p.Bounds.Width:0.#} × {p.Bounds.Height:0.#} мм   ·   {p.Quantity} шт.");
        if(selected>=0&&selected<parts.Count)items.SelectedIndex=selected;
    }
    private static double Compactness(NestingResult layout)=>NestingQuality.Score(layout);

    private static string OccupiedFootprint(NestingResult layout)
    {
        return string.Join("; ",layout.Sheets.Where(s=>s.Placements.Count>0).Select(s=>
        {
            double width=s.Placements.Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxX);
            double height=s.Placements.Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxY);
            return $"{width:0.#} × {height:0.#} мм";
        }));
    }
    private void SetOptimizationBusy(bool busy)
    {
        foreach(var control in busyControls)
        {
            // Only the existing current-layout export may be unsafe; disabled during search.
            if(!control.IsDisposed)control.Enabled=!busy;
        }
        stopButton.Enabled=busy;
        optimizationButton.Enabled=!busy;
        if(!busy)UpdateView();
    }

    private async Task OptimizeAsync()
    {
        if(activeOptimization!=null)return;
        if(parts.Count==0)
        {
            MessageBox.Show(this,"Сначала добавьте DXF-развёртки.","Нестинг",
                MessageBoxButtons.OK,MessageBoxIcon.Information);return;
        }
        var distinctMaterials=parts.Select(p=>(Material:p.Material.Trim().ToUpperInvariant(),
            Thickness:Math.Round(p.ThicknessMm,4))).Distinct().Count();
        if(distinctMaterials>1)
        {
            MessageBox.Show(this,"В одной карте раскроя обнаружены разные материалы или толщины. "+
                "Автоматическое объединение таких деталей пока запрещено.",
                "Несовместимые заготовки",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            return;
        }
        if(result!=null &&
            MessageBox.Show(this,"Нестинг может заменить текущую ручную раскладку более компактной. "+
                "Рекомендуется сначала сохранить её через «Проект → Сохранить». Продолжить?",
                "Оптимизация текущей раскладки",MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)
            return;
        var sheetOptions=new NestingOptions((double)width.Value,(double)height.Value,
            (double)gap.Value,(double)margin.Value);
        int rotation=angleSelector.SelectedIndex switch{1=>45,2=>30,3=>15,_=>90};
        var settings=effortSelector.SelectedIndex switch
        {
            0=>new IrregularNestingSettings(Trials:3,RotationStepDegrees:rotation,
                MaxCandidatesPerPlacement:180,TimeLimitSeconds:15),
            2=>new IrregularNestingSettings(Trials:16,RotationStepDegrees:rotation,
                MaxCandidatesPerPlacement:480,TimeLimitSeconds:90),
            _=>new IrregularNestingSettings(Trials:7,RotationStepDegrees:rotation,
                MaxCandidatesPerPlacement:300,TimeLimitSeconds:30)
        };
        var current=result;
        using var cancel=new CancellationTokenSource();
        activeOptimization=cancel;
        var stopwatch=System.Diagnostics.Stopwatch.StartNew();
        SetOptimizationBusy(true);
        status.Text="Подготовка контуров. Далее: вложение в вырезы, GA/ALNS и переуплотнение...";
        var progress=new Progress<IrregularNestingProgress>(p=>
        {
            if(!IsDisposed && ReferenceEquals(activeOptimization,cancel))
                status.Text=$"Нестинг: {p.Message} · "+
                    $"{p.Sheets} лист(ов), использование {p.UtilizationPercent:0.##}%. "+
                    "«Стоп» — прервать.";
        });
        try
        {
            var outcome=await Task.Run(()=>IrregularNestingOptimizer.Optimize(
                parts.ToArray(),sheetOptions,settings,p=>
                    ((IProgress<IrregularNestingProgress>)progress).Report(p),
                cancel.Token,current),cancel.Token);
            if(IsDisposed)return;
            bool currentSafe=current!=null && current.TotalCount==parts.Sum(p=>p.Quantity) &&
                LayoutSafety.ValidateAll(current,out _);
            bool better=!currentSafe||Compactness(outcome.Layout)+1e-6<Compactness(current!);
            if(better)
            {
                session.AdoptLayout(outcome.Layout,"optimize",
                    $"Геометрическая оптимизация: {outcome.Layout.Sheets.Count} лист(ов), "+
                    $"использование {outcome.UtilizationPercent:0.##}%",true,
                    $"попыток {outcome.Attempts}, {stopwatch.Elapsed.TotalSeconds:0.#} с");
                currentSheet=0;
                preview.ClearHistory();
                UpdateView();
            }
            else
            {
                session.RecordAttempt("optimize",
                    "Оптимизация не улучшила текущую раскладку",false,
                    $"попыток {outcome.Attempts}, {stopwatch.Elapsed.TotalSeconds:0.#} с");
            }
            status.Text=better?
                $"Нестинг: {outcome.Layout.Sheets.Count} лист(ов), "+
                $"использование {outcome.UtilizationPercent:0.##}%, "+
                $"попыток {outcome.Attempts}, время {stopwatch.Elapsed.TotalSeconds:0.#} с. "+
                $"Занято: {OccupiedFootprint(outcome.Layout)}. "+
                $"Наибольший краевой прямоугольный остаток: {NestingQuality.Measure(outcome.Layout).LargestCleanEdgeRemnantMm2/1e6:0.###} м².":
                $"Поиск завершён за {stopwatch.Elapsed.TotalSeconds:0.#} с. "+
                "Текущая раскладка не хуже найденной; она сохранена без изменений.";
        }
        catch(OperationCanceledException)
        {
            if(!IsDisposed)status.Text="Поиск остановлен. Предыдущая раскладка сохранена.";
        }
        catch(Exception ex)
        {
            if(!IsDisposed)MessageBox.Show(this,ex.Message,"Ошибка нестинга",
                MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
        finally
        {
            activeOptimization=null;
            if(!IsDisposed)SetOptimizationBusy(false);
        }
    }
    void Calculate()
    {
        try
        {
            var layout=ShelfNesting.Place(parts,new((double)width.Value,(double)height.Value,(double)gap.Value,(double)margin.Value));
            session.AdoptLayout(layout,"shelf",$"Простая раскладка: {layout.Sheets.Count} лист(ов)");
            currentSheet=0;preview.ClearHistory();UpdateView();status.Text=$"{layout.TotalCount} деталей, {layout.Sheets.Count} листов. Алгоритм: размещение по габаритам, без поворота.";
        }
        catch(Exception ex){session.ClearLayout("shelf","Раскладка не удалась: "+ex.Message);preview.ClearHistory();UpdateView();MessageBox.Show(this,ex.Message,"Не удалось разместить",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
    void UpdateView(){preview.Data=result;preview.Sheet=currentSheet;preview.ResetSelection();preview.Revalidate();preview.Invalidate();export.Enabled=CanExport();}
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
    void SaveProject()
    {
        if(result==null){MessageBox.Show(this,"Сначала рассчитайте раскладку.");return;}
        if(!LayoutSafety.ValidateAll(result,out var reason))
        {MessageBox.Show(this,"Нельзя сохранить небезопасную раскладку: "+reason);return;}
        using var dialog=new SaveFileDialog{Title="Сохранить раскладку Consysto",
            Filter="Проект Consysto Nesting (*.cnest)|*.cnest",
            DefaultExt="cnest",AddExtension=true,FileName="Consysto Nesting.cnest"};
        if(dialog.ShowDialog(this)!=DialogResult.OK)return;
        try
        {
            NestingProjectStore.Save(dialog.FileName,parts,layerMaps,result,allowDraft:true);
            status.Text=(CanExport()?"Сохранён проект: ":"Сохранён ЧЕРНОВИК с пересечениями: ")+dialog.FileName;
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Не удалось сохранить проект",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
    void OpenProject()
    {
        using var dialog=new OpenFileDialog{Title="Открыть раскладку Consysto",
            Filter="Проект Consysto Nesting (*.cnest)|*.cnest"};
        if(dialog.ShowDialog(this)!=DialogResult.OK)return;
        try
        {
            var loaded=NestingProjectStore.Load(dialog.FileName);
            var o=loaded.Layout.Options;
            if(o.SheetWidthMm<(double)width.Minimum||o.SheetWidthMm>(double)width.Maximum||
               o.SheetHeightMm<(double)height.Minimum||o.SheetHeightMm>(double)height.Maximum||
               o.GapMm<(double)gap.Minimum||o.GapMm>(double)gap.Maximum||
               o.MarginMm<(double)margin.Minimum||o.MarginMm>(double)margin.Maximum)
                throw new InvalidDataException("Параметры сохранённого листа выходят за пределы интерфейса.");
            preview.ClearHistory();
            width.Value=(decimal)o.SheetWidthMm;height.Value=(decimal)o.SheetHeightMm;
            gap.Value=(decimal)o.GapMm;margin.Value=(decimal)o.MarginMm;
            session.LoadProject(loaded.Parts,loaded.LayerMaps,loaded.Layout,
                "Открыт проект: "+dialog.FileName);
            currentSheet=0;
            UpdateList();UpdateView();
            status.Text="Открыт проект: "+dialog.FileName;
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Не удалось открыть проект",MessageBoxButtons.OK,MessageBoxIcon.Error);}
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

    private static string VersionText=>
        typeof(MainForm).Assembly.GetName().Version?.ToString(3)??"0.1.11";

    private void StartIpc()
    {
        if(ipc!=null||router==null)return;
        ipc=new NestingIpcServer((operation,arguments)=>
            Task.FromResult(router.Execute(operation,arguments)));
        if(ipc.TryStart(out var error))return;
        ipc=null;
        try
        {
            string folder=Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),"Consysto","Nesting");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder,"ipc-errors.log"),
                $"{DateTimeOffset.Now:O} {error}{Environment.NewLine}");
        }
        catch{/* The application works without the local MCP bridge. */}
    }

    /// <summary>Shows or hides the yellow proposal bar. While a proposal is
    /// pending the canvas switches to review mode: edits are suspended so the
    /// operator decides on exactly the layout the agent measured.</summary>
    private void ShowProposalState()
    {
        var pending=workspace.Pending;
        if(proposalBar==null||proposalLabel==null||proposalRow==null)return;
        if(pending==null)
        {
            proposalBar.Visible=false;
            proposalRow.Height=0;
            preview.ReviewMode=false;
            return;
        }
        var shown=LayoutSnapshot.Proposal(pending);
        var current=LayoutSnapshot.Evaluate(session)?.UtilizationPercent??0;
        proposalLabel.Text=$"Предложение ИИ: листов {pending.Layout.Sheets.Count}, "+
            $"деталей {pending.Layout.TotalCount}"+
            (shown.Evaluation==null?"":$", использование {shown.Evaluation.UtilizationPercent:0.##}% "+
            $"(сейчас {current:0.##}%)")+
            " — применить? Текущая раскладка защищена до вашего решения.";
        proposalBar.Visible=true;
        proposalRow.Height=44;
        preview.ReviewMode=true;
        status.Text="ИИ предложил вариант раскладки. Применить или отклонить.";
    }

    private void ApplyProposal()
    {
        var outcome=workspace.ApplyPending();
        status.Text=outcome.Ok?outcome.Reason:"Не применено: "+outcome.Reason;
        if(outcome.Ok)
        {
            preview.ClearHistory();
            currentSheet=0;
            UpdateView();
        }
    }
}
