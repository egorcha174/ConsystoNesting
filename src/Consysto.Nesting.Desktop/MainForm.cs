using System.Reflection;
using System.Text.Json;
using Consysto.Nesting.Core;
using Consysto.Nesting.Ipc;
using Consysto.Nesting.Rendering;

namespace Consysto.Nesting.Desktop;

internal sealed partial class MainForm : Form
{
    readonly LayoutWorkspace workspace = new();
    readonly LayoutSession session;
    readonly List<PartDefinition> parts;
    readonly List<Dictionary<string, LayerOperation>> layerMaps;
    readonly UiSettings uiSettings = UiSettings.Load();

    readonly DataGridView partsGrid = new();
    readonly ComboBox presetSelector = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 165 };
    readonly NumericUpDown width = Number(3000, 100, 10000), height = Number(1500, 100, 10000),
        gap = Number(8, 0, 500), margin = Number(10, 0, 500);

    readonly LayoutEditorView preview = new() { Dock = DockStyle.Fill, BackColor = Color.White };
    readonly Label status = new() { Dock = DockStyle.Fill, ForeColor = Color.FromArgb(62, 82, 96), TextAlign = ContentAlignment.MiddleLeft };
    readonly ComboBox angleSelector = new() { Width = 64, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly ComboBox effortSelector = new() { Width = 86, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly FlowLayoutPanel sheetActionsPanel = new() { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = false, Padding = new Padding(0, 4, 0, 2) };
    readonly FlowLayoutPanel sheetThumbnailsPanel = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(6, 4, 6, 6), BackColor = Color.FromArgb(242, 246, 249) };
    readonly Panel addSheetHost = new() { Size = new Size(144, 42), Margin = new Padding(0, 2, 0, 6), BackColor = Color.Transparent };
    readonly CircleAddButton addSheetButton = new() { Location = new Point(55, 4) };
    readonly CheckBox manualMirrorCheck = new() { Text = AppLoc.T("Зерк.", "Mirror"), AutoSize = true, BackColor = Color.Transparent };
    readonly Label sheetsHeaderLabel = new() { Dock = DockStyle.Top, Height = 26, Text = AppLoc.T("Листы (1)", "Sheets (1)"), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0), Font = new Font("Segoe UI Semibold", 9f), ForeColor = Color.FromArgb(46, 62, 76), BackColor = Color.FromArgb(234, 240, 245) };
    readonly Dictionary<(PartDefinition Part, long Angle100, bool Mirrored), NestingShape?> thumbnailShapeCache = new(PartTupleComparers.PartLongBool);

    ToolStripButton? optimizeBtn;
    ToolStripButton? optimizeSheetBtn;
    ToolStripButton? stopBtn;
    ToolStripButton? exportBtn;
    ToolStripButton? exportLxdsBtn;
    ToolStripButton? colorBtn;
    readonly List<ToolStripItem> busyRibbonItems = new();
    readonly List<Control> busyControls = new();

    bool syncingSheetControls;
    bool syncingGrid;
    bool updatingView;
    CancellationTokenSource? activeOptimization;
    NestingResult? activeLiveLayout;
    NestingIpcServer? ipc;
    NestingRouter? router;
    Panel? proposalBar;
    Label? proposalLabel;
    RowStyle? proposalRow;
    bool showingProposalPreview;
    Guid lastProposalId;
    TableLayoutPanel? legacyRoot;
    Panel? startupSplash;
    private NestingResult? result => session.Layout;
    int currentSheet;
    string? lastSavedWorkSignature;
    private readonly Dictionary<PartDefinition, int> kitBaseQuantities = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PartDefinition> defaultMaterialParts = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, StockGroupConfig> stockGroupConfigs = new(StringComparer.OrdinalIgnoreCase);
    private int lastAppliedKitCount;
    private int? lastRequestedMaxKits;
    private int activeLiveBestKits;
    private IReadOnlyList<PartDefinition>? activeLiveBestParts;
    private bool manualGapMarginOverride;
    private double mcpReserveRightMm;
    private string? mcpProjectPath;
    private CancellationTokenSource? activeMcpNestingCts;
    private readonly object mcpCtsGate = new();

    static NumericUpDown Number(int start, int low, int high) => new() { Minimum = low, Maximum = high, Value = start, Width = 78 };

    public MainForm()
    {
        session = workspace.Session;
        parts = session.Parts;
        layerMaps = session.LayerMaps;
        router = new NestingRouter(workspace, new DesktopHostBridge(this), "Consysto Nesting", VersionText);
        workspace.ProposalChanged += () =>
        {
            if (IsDisposed) return;
            if (InvokeRequired) BeginInvoke(ShowProposalState);
            else ShowProposalState();
        };

        Text = AppLoc.T("Consysto Nesting — контурный раскрой", "Consysto Nesting — Contour Nesting");
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Size = new Size(1340, 840);
        MinimumSize = new Size(760, 520);
        Font = new Font("Segoe UI", 9.5f);
        var bootDark = ResolveDarkTheme();
        var bootColors = ResolveCaramelColors(bootDark);
        BackColor = bootColors.Page;
        KeyPreview = true;
        KeyDown += MainFormKeyDown;
        FormClosing += MainForm_FormClosing;
        SizeChanged += (_, _) => SyncWebViewBounds();
        ResizeEnd += (_, _) => SyncWebViewBounds();
        DpiChanged += (_, _) => SyncWebViewBounds();

        preview.Notify = message =>
        {
            status.Text = message;
            if (webActive && webReady) SendWebToast(message);
        };
        preview.SourceParts = parts;
        preview.SourceMappings = layerMaps;
        preview.Session = session;
        preview.ColorByPart = uiSettings.ColorByPart;
        preview.Changed = () =>
        {
            currentSheet = preview.Sheet;
            if (result != null)
            {
                var curOpt = result.OptionsFor(currentSheet);
                if (Math.Abs((double)width.Value - curOpt.SheetWidthMm) > 0.01 ||
                    Math.Abs((double)height.Value - curOpt.SheetHeightMm) > 0.01)
                {
                    syncingSheetControls = true;
                    try
                    {
                        width.Value = (decimal)Math.Clamp(curOpt.SheetWidthMm, (double)width.Minimum, (double)width.Maximum);
                        height.Value = (decimal)Math.Clamp(curOpt.SheetHeightMm, (double)height.Minimum, (double)height.Maximum);
                        SyncPresetSelectionToCurrentSize();
                    }
                    finally { syncingSheetControls = false; }
                    pendingFitSheet = true;
                }
            }
            if (partsGrid.RowCount != parts.Count) UpdateList();
            if (!updatingView && activeOptimization == null)
                RefreshSheetThumbnails(result);
            if (exportBtn != null) exportBtn.Enabled = CanExport();
            if (exportLxdsBtn != null) exportLxdsBtn.Enabled = CanExport();
        };

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, Padding = new Padding(0) };
        legacyRoot = root;
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Ribbon
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // Workspace split
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30)); // Status bar
        Controls.Add(root);

        var ribbon = BuildRibbon();
        root.Controls.Add(ribbon, 0, 0);

        var split = new SplitContainer { Dock = DockStyle.Fill, BackColor = Color.FromArgb(228, 234, 239) };
        root.Controls.Add(split, 0, 1);
        Load += (_, _) => _ = InitializeWebHostSafelyAsync();
        Shown += (_, _) =>
        {
            int available = split.ClientSize.Width - split.SplitterWidth;
            if (available >= 740)
            {
                split.Panel1MinSize = 310;
                split.Panel2MinSize = 420;
                split.SplitterDistance = Math.Clamp(385, 310, available - 420);
            }
            StartIpc();
        };

        BuildLeftPanel(split.Panel1);
        BuildRightPanel(split.Panel2);

        var statusWrap = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(234, 240, 244), Padding = new Padding(10, 0, 10, 0) };
        statusWrap.Controls.Add(status);
        status.Text = AppLoc.T("Перетащите DXF на окно или нажмите «+ DXF». Назначьте слои: рез / гравировка / гибы.", "Drag & drop DXF files onto the window or click \"+ DXF\". Assign layers: cut / engrave / bend.");
        root.Controls.Add(statusWrap, 0, 2);

        AllowDrop = true;
        DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (e.Data?.GetData(DataFormats.FileDrop) is string[] files) BeginInvoke(async () => await HandleDroppedPathsAsync(files, files.Length)); };

        if (!string.Equals(Environment.GetEnvironmentVariable("CONSYSTO_NO_WEBVIEW"), "1", StringComparison.Ordinal))
        {
            startupSplash = BuildStartupSplash(bootColors);
            Controls.Add(startupSplash);
            startupSplash.BringToFront();
        }

        MarkProjectClean();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyNativeWindowTheme(ResolveDarkTheme());
    }

    private string CurrentWorkSignature()
    {
        bool hasGraphics = result != null && result.Sheets.Any(s => s.Graphics.Count > 0);
        bool hasPlacements = result != null && result.Sheets.Any(s => s.Placements.Count > 0);
        if (parts.Count == 0 && !hasGraphics && !hasPlacements)
            return "";
        var sb = new System.Text.StringBuilder(session.RevisionId);
        if (result != null)
        {
            foreach (var sh in result.Sheets)
            {
                if (sh.Graphics.Count == 0) continue;
                sb.Append($"|S{sh.Index}");
                foreach (var g in sh.Graphics)
                    sb.Append(System.FormattableString.Invariant($";{g.Id:N},{g.Layer},{(int)g.Kind},{g.X1:R},{g.Y1:R},{g.X2:R},{g.Y2:R},{g.Text},{g.CornerRadius:R},{g.ArcSweepDegrees:R}"));
            }
        }
        return sb.ToString();
    }

    internal bool HasUnsavedChanges()
    {
        string sig = CurrentWorkSignature();
        return sig.Length > 0 && !string.Equals(sig, lastSavedWorkSignature, StringComparison.Ordinal);
    }

    private void MarkProjectClean() => lastSavedWorkSignature = CurrentWorkSignature();

    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing &&
            !string.Equals(Environment.GetEnvironmentVariable("CONSYSTO_NO_CLOSE_PROMPT"), "1", StringComparison.Ordinal) &&
            HasUnsavedChanges())
        {
            if (result != null)
            {
                var answer = MessageBox.Show(this,
                    AppLoc.T("В проекте есть несохранённые изменения. Сохранить проект (.cnest) перед закрытием?",
                             "The project has unsaved changes. Save the project (.cnest) before closing?"),
                    AppLoc.T("Сохранение проекта", "Save project"),
                    MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
                if (answer == DialogResult.Cancel)
                {
                    e.Cancel = true;
                    return;
                }
                if (answer == DialogResult.Yes && !SaveProject())
                {
                    e.Cancel = true;
                    return;
                }
            }
            else
            {
                var answer = MessageBox.Show(this,
                    AppLoc.T("В проект добавлены детали, но раскладка ещё не рассчитана и не сохранена. Закрыть программу без сохранения?",
                             "Parts have been added, but the layout has not been calculated or saved yet. Close without saving?"),
                    AppLoc.T("Закрытие программы", "Close application"),
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
        }

        activeOptimization?.Cancel();
        _ = ipc?.DisposeAsync();
        StopWebHost();
    }

    private ToolStrip BuildRibbon()
    {
        var strip = new ToolStrip
        {
            Dock = DockStyle.Fill,
            GripStyle = ToolStripGripStyle.Hidden,
            ImageScalingSize = new Size(22, 22),
            BackColor = Color.FromArgb(248, 250, 252),
            Padding = new Padding(6, 4, 6, 4),
            Renderer = new ToolStripProfessionalRenderer()
        };

        ToolStripButton MakeBtn(string text, string icon, Action onClick, string? tip = null, bool busyLock = true)
        {
            var b = new ToolStripButton(text, ToolbarIcons.Create(icon))
            {
                TextImageRelation = TextImageRelation.ImageAboveText,
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
                Padding = new Padding(4, 2, 4, 2),
                Margin = new Padding(1, 0, 1, 0),
                ToolTipText = tip ?? text
            };
            b.Click += (_, _) => onClick();
            if (busyLock) busyRibbonItems.Add(b);
            return b;
        }

        // Group 1: File / Project
        strip.Items.Add(MakeBtn(AppLoc.T("Новый", "New"), "newProj", () => NewProject(), AppLoc.T("Очистить проект и начать заново", "Clear project and start new")));
        strip.Items.Add(MakeBtn("+ DXF", "add", ImportDialog, AppLoc.T("Добавить DXF-детали", "Add DXF parts")));
        strip.Items.Add(MakeBtn(AppLoc.T("Открыть", "Open"), "open", OpenProject, AppLoc.T("Открыть проект (.cnest / .lxds)", "Open project (.cnest / .lxds)")));
        strip.Items.Add(MakeBtn(AppLoc.T("Сохранить", "Save"), "save", () => SaveProject(), AppLoc.T("Сохранить проект (.cnest)", "Save project (.cnest)")));
        strip.Items.Add(MakeBtn(AppLoc.T("Слои", "Layers"), "layers", EditLayers, AppLoc.T("Настроить слои выбранной детали", "Configure layers for selected part")));
        exportBtn = MakeBtn(AppLoc.T("Экспорт", "Export"), "export", Export, AppLoc.T("Экспортировать карты раскроя в DXF", "Export nesting layouts to DXF"));
        exportBtn.Enabled = false;
        strip.Items.Add(exportBtn);
        exportLxdsBtn = MakeBtn("LXDS", "export", ExportLxds, AppLoc.T("Экспортировать проект в CypCut (.lxds)", "Export project to CypCut (.lxds)"));
        exportLxdsBtn.Enabled = false;
        strip.Items.Add(exportLxdsBtn);
        strip.Items.Add(MakeBtn("PNG", "png", SavePreview, AppLoc.T("Сохранить снимок листа в PNG", "Save sheet snapshot to PNG")));
        strip.Items.Add(new ToolStripSeparator());

        // Group 2: Nesting / Optimize
        optimizeBtn = MakeBtn(AppLoc.T("Оптимизировать", "Optimize"), "optimize", async () => await OptimizeAsync(),
            AppLoc.T("Геометрический контурный нестинг всего проекта", "Geometric contour nesting of the entire project"), busyLock: false);
        optimizeBtn.Font = new Font(strip.Font, FontStyle.Bold);
        optimizeBtn.ForeColor = Color.FromArgb(20, 105, 82);
        strip.Items.Add(optimizeBtn);

        optimizeSheetBtn = MakeBtn(AppLoc.T("Оптим. лист", "Opt. sheet"), "optSheet", async () => await OptimizeCurrentSheetAsync(),
            AppLoc.T("Оптимизировать раскладку только на выбранном листе", "Optimize layout on the current sheet only"), busyLock: false);
        strip.Items.Add(optimizeSheetBtn);

        stopBtn = MakeBtn(AppLoc.T("Стоп", "Stop"), "stop", () =>
        {
            activeOptimization?.Cancel();
            status.Text = AppLoc.T("Остановка оптимизации...", "Stopping optimization...");
        }, AppLoc.T("Прервать расчёт", "Abort optimization"), busyLock: false);
        stopBtn.Enabled = false;
        strip.Items.Add(stopBtn);

        strip.Items.Add(MakeBtn(AppLoc.T("Простая", "Simple"), "simple", Calculate, AppLoc.T("Быстрая прямоугольная раскладка без поворота", "Quick rectangular layout without rotation")));

        angleSelector.Items.AddRange(new object[] { "90°", "45°", "30°", "15°", "1°" });
        angleSelector.SelectedIndex = 0;
        effortSelector.Items.AddRange(new object[]
        {
            AppLoc.T("15 сек", "15 sec"),
            AppLoc.T("30 сек", "30 sec"),
            AppLoc.T("90 сек", "90 sec"),
            AppLoc.T("3 мин", "3 min"),
            AppLoc.T("5 мин", "5 min"),
            AppLoc.T("10 мин", "10 min")
        });
        effortSelector.SelectedIndex = 1;

        var optParamsHost = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            AutoSize = true,
            BackColor = Color.Transparent,
            Margin = new Padding(4, 2, 4, 0)
        };
        optParamsHost.Controls.Add(angleSelector);
        optParamsHost.Controls.Add(effortSelector);
        var hostItem = new ToolStripControlHost(optParamsHost) { Margin = new Padding(2, 0, 2, 0) };
        strip.Items.Add(hostItem);
        busyControls.Add(angleSelector);
        busyControls.Add(effortSelector);
        strip.Items.Add(new ToolStripSeparator());

        // Group 3: Transform & Mirror
        strip.Items.Add(MakeBtn("↶ 15°", "rotLeft", () => preview.RotateSelected(15), AppLoc.T("Повернуть влево на 15°", "Rotate left 15°")));
        strip.Items.Add(MakeBtn("15° ↷", "rotRight", () => preview.RotateSelected(-15), AppLoc.T("Повернуть вправо на 15°", "Rotate right 15°")));
        strip.Items.Add(MakeBtn("90° ↷", "rot90", () => preview.RotateSelected(-90), AppLoc.T("Повернуть на 90°", "Rotate 90°")));
        strip.Items.Add(MakeBtn(AppLoc.T("Кажд. 90°", "Each 90°"), "rot90", () => preview.RotateSelected(-90, true), AppLoc.T("Повернуть каждую деталь вокруг своего центра", "Rotate each part around its own center")));

        var mirrorHost = new ToolStripControlHost(manualMirrorCheck) { Margin = new Padding(4, 0, 2, 0) };
        strip.Items.Add(mirrorHost);
        busyControls.Add(manualMirrorCheck);
        strip.Items.Add(MakeBtn(AppLoc.T("Отразить", "Mirror"), "mirror", () =>
        {
            if (!manualMirrorCheck.Checked)
            {
                MessageBox.Show(this,
                    AppLoc.T(
                        "Зеркалирование меняет деталь. Включите галочку «Зерк.» рядом для ручного отражения, если это допустимо технологически.",
                        "Mirroring alters the part geometry. Enable the \"Mirror\" checkbox nearby to allow manual mirroring if technologically permitted."),
                    AppLoc.T("Технологическое ограничение", "Process constraint"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            preview.MirrorSelected();
        }, AppLoc.T("Отразить выбранные детали", "Mirror selected parts")));
        strip.Items.Add(new ToolStripSeparator());

        // Group 4: Edit & Align
        strip.Items.Add(MakeBtn(AppLoc.T("Все", "All"), "selectAll", () => preview.SelectAll(), AppLoc.T("Выбрать все детали на листе (Ctrl+A)", "Select all parts on sheet (Ctrl+A)")));
        strip.Items.Add(MakeBtn(AppLoc.T("Копир.", "Copy"), "copy", () => preview.CopySelection(), AppLoc.T("Копировать (Ctrl+C)", "Copy (Ctrl+C)")));
        strip.Items.Add(MakeBtn(AppLoc.T("Вырез.", "Cut"), "cut", () => preview.CutSelection(), AppLoc.T("Вырезать (Ctrl+X)", "Cut (Ctrl+X)")));
        strip.Items.Add(MakeBtn(AppLoc.T("Встав.", "Paste"), "paste", () => preview.PasteSelection(), AppLoc.T("Вставить (Ctrl+V)", "Paste (Ctrl+V)")));

        var alignmentMenu = new ContextMenuStrip();
        foreach (var pair in new[]
        {
            (AppLoc.T("Левые края", "Left edges"), LayoutAlignment.Left), (AppLoc.T("Правые края", "Right edges"), LayoutAlignment.Right),
            (AppLoc.T("Верхние края", "Top edges"), LayoutAlignment.Top), (AppLoc.T("Нижние края", "Bottom edges"), LayoutAlignment.Bottom),
            (AppLoc.T("Центры по X", "Centers X"), LayoutAlignment.CenterX), (AppLoc.T("Центры по Y", "Centers Y"), LayoutAlignment.CenterY)
        })
        {
            var mode = pair.Item2;
            alignmentMenu.Items.Add(pair.Item1, null, (_, _) => preview.AlignSelected(mode));
        }
        var alignDrop = new ToolStripDropDownButton(AppLoc.T("Выровн.", "Align"), ToolbarIcons.Create("align"))
        {
            TextImageRelation = TextImageRelation.ImageAboveText,
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            DropDown = alignmentMenu
        };
        busyRibbonItems.Add(alignDrop);
        strip.Items.Add(alignDrop);

        var distMenu = new ContextMenuStrip();
        distMenu.Items.Add(AppLoc.T("По горизонтали", "Horizontally"), null, (_, _) => preview.DistributeSelected(LayoutDistribution.Horizontal));
        distMenu.Items.Add(AppLoc.T("По вертикали", "Vertically"), null, (_, _) => preview.DistributeSelected(LayoutDistribution.Vertical));
        var distDrop = new ToolStripDropDownButton(AppLoc.T("Интервал", "Distribute"), ToolbarIcons.Create("dist"))
        {
            TextImageRelation = TextImageRelation.ImageAboveText,
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            DropDown = distMenu
        };
        busyRibbonItems.Add(distDrop);
        strip.Items.Add(distDrop);
        strip.Items.Add(new ToolStripSeparator());

        // Group 5: View & Settings
        strip.Items.Add(MakeBtn(AppLoc.T("Лист", "Sheet"), "fitSheet", () => preview.FitSheet(), AppLoc.T("Вписать лист в экран", "Fit sheet to screen")));
        strip.Items.Add(MakeBtn(AppLoc.T("К детал.", "Fit sel."), "fitSel", () => preview.FitSelection(), AppLoc.T("Приблизить к выделенному", "Zoom to selection")));
        colorBtn = MakeBtn(AppLoc.T("Цвет дет.", "Part colors"), "color", () =>
        {
            if (colorBtn == null) return;
            preview.ColorByPart = colorBtn.Checked;
            uiSettings.ColorByPart = colorBtn.Checked;
            uiSettings.Save();
            preview.Invalidate();
            RefreshSheetThumbnails(activeLiveLayout ?? result);
        }, AppLoc.T("Окрашивать каждую уникальную деталь в свой цвет", "Color each unique part differently"));
        colorBtn.CheckOnClick = true;
        colorBtn.Checked = uiSettings.ColorByPart;
        strip.Items.Add(colorBtn);
        strip.Items.Add(MakeBtn(AppLoc.T("Настройки", "Settings"), "settings", OpenSettings, AppLoc.T("Форматы листов, импорт и CAD", "Sheet presets, import, and CAD")));

        return strip;
    }

    private void BuildLeftPanel(SplitterPanel panel)
    {
        panel.BackColor = Color.White;
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, Padding = new Padding(8) };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Sheet presets & params
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, 32)); // Parts header
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // Parts grid
        panel.Controls.Add(left);

        // Sheet size & gap/margin compact block
        var sheetBox = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 4, AutoSize = true, Margin = new Padding(0, 0, 0, 6) };
        sheetBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        sheetBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        sheetBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        sheetBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));

        var presetRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Height = 30, Margin = new Padding(0, 0, 0, 4) };
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 34));
        presetRow.Controls.Add(new Label { Text = AppLoc.T("Формат:", "Preset:"), AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 6, 0), Font = new Font("Segoe UI Semibold", 9f) }, 0, 0);
        presetSelector.Dock = DockStyle.Fill;
        presetSelector.Margin = new Padding(0, 2, 4, 2);
        presetRow.Controls.Add(presetSelector, 1, 0);
        var cfgBtn = new Button
        {
            Image = ToolbarIcons.Create("sheetPreset", 18),
            Size = new Size(30, 24),
            Anchor = AnchorStyles.Left,
            FlatStyle = FlatStyle.Flat,
            Margin = new Padding(0, 1, 0, 1)
        };
        new ToolTip().SetToolTip(cfgBtn, AppLoc.T("Настроить список форматов листов", "Configure sheet preset list"));
        cfgBtn.Click += (_, _) => OpenSettings();
        presetRow.Controls.Add(cfgBtn, 2, 0);
        sheetBox.SetColumnSpan(presetRow, 4);
        sheetBox.Controls.Add(presetRow, 0, 0);

        void AddField(string title, NumericUpDown box, int col)
        {
            var fp = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Margin = new Padding(0, 0, 4, 0) };
            fp.Controls.Add(new Label { Text = title, AutoSize = true, Font = new Font("Segoe UI", 8.5f), ForeColor = Color.FromArgb(80, 95, 110) });
            fp.Controls.Add(box);
            sheetBox.Controls.Add(fp, col, 1);
        }
        AddField(AppLoc.T("Лист X, мм", "Sheet X, mm"), width, 0);
        AddField(AppLoc.T("Лист Y, мм", "Sheet Y, mm"), height, 1);
        AddField(AppLoc.T("Зазор, мм", "Gap, mm"), gap, 2);
        AddField(AppLoc.T("Отступ, мм", "Margin, mm"), margin, 3);
        left.Controls.Add(sheetBox, 0, 0);

        RefreshPresetSelector();
        presetSelector.SelectedIndexChanged += (_, _) =>
        {
            if (syncingSheetControls || presetSelector.SelectedIndex < 0) return;
            if (presetSelector.SelectedIndex < uiSettings.SheetPresets.Count)
            {
                var p = uiSettings.SheetPresets[presetSelector.SelectedIndex];
                syncingSheetControls = true;
                try
                {
                    width.Value = (decimal)Math.Clamp(p.WidthMm, (double)width.Minimum, (double)width.Maximum);
                    height.Value = (decimal)Math.Clamp(p.HeightMm, (double)height.Minimum, (double)height.Maximum);
                }
                finally { syncingSheetControls = false; }
                OnSheetOptionsChanged();
            }
        };
        foreach (var n in new[] { width, height, gap, margin })
        {
            n.ValueChanged += (_, _) =>
            {
                if (syncingSheetControls) return;
                SyncPresetSelectionToCurrentSize();
                OnSheetOptionsChanged();
            };
        }

        // Header
        var partsHeader = new Panel { Dock = DockStyle.Fill };
        partsHeader.Controls.Add(new Label { Text = AppLoc.T("Детали проекта", "Project parts"), AutoSize = true, Dock = DockStyle.Left, Font = new Font("Segoe UI Semibold", 9.5f), Padding = new Padding(0, 4, 0, 0) });
        var mergeBtn = new Button
        {
            Text = AppLoc.T("Объед. дубли", "Merge dupes"),
            AutoSize = true,
            Dock = DockStyle.Right,
            Height = 24,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 8.5f),
            BackColor = Color.FromArgb(242, 246, 249)
        };
        mergeBtn.FlatAppearance.BorderColor = Color.FromArgb(200, 212, 222);
        mergeBtn.Click += (_, _) => ConsolidateIdenticalParts();
        new ToolTip().SetToolTip(mergeBtn, AppLoc.T("Найти одинаковые детали в списке и объединить их количество (сохраняя раскладку)", "Find identical parts in the list and merge their quantities (preserving layout)"));
        partsHeader.Controls.Add(mergeBtn);
        left.Controls.Add(partsHeader, 0, 1);

        // CypCut-style parts grid with preview, dimensions, inline qty, inline mirror
        ConfigurePartsGrid();
        left.Controls.Add(partsGrid, 0, 2);

        busyControls.AddRange(new Control[] { presetSelector, cfgBtn, mergeBtn, width, height, gap, margin, partsGrid });
    }

    private void ConfigurePartsGrid()
    {
        partsGrid.Dock = DockStyle.Fill;
        partsGrid.AllowUserToAddRows = false;
        partsGrid.AllowUserToDeleteRows = false;
        partsGrid.RowHeadersVisible = false;
        partsGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        partsGrid.MultiSelect = false;
        partsGrid.BackgroundColor = Color.White;
        partsGrid.BorderStyle = BorderStyle.FixedSingle;
        partsGrid.GridColor = Color.FromArgb(232, 238, 242);
        partsGrid.RowTemplate.Height = 50;
        partsGrid.ColumnHeadersHeight = 28;
        partsGrid.EnableHeadersVisualStyles = false;
        partsGrid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(242, 246, 249);
        partsGrid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI Semibold", 8.5f);
        partsGrid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(224, 240, 248);
        partsGrid.DefaultCellStyle.SelectionForeColor = Color.Black;
        typeof(DataGridView).InvokeMember("DoubleBuffered",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.SetProperty,
            null, partsGrid, new object[] { true });

        partsGrid.Columns.Add(new DataGridViewImageColumn
        {
            HeaderText = AppLoc.T("Эскиз", "Preview"),
            Width = 52,
            ImageLayout = DataGridViewImageCellLayout.Zoom,
            ReadOnly = true
        });
        var infoCol = new DataGridViewTextBoxColumn
        {
            HeaderText = AppLoc.T("Деталь / габариты", "Part / dimensions"),
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            ReadOnly = true
        };
        infoCol.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        partsGrid.Columns.Add(infoCol);
        partsGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = AppLoc.T("Кол-во", "Qty"),
            Width = 52
        });
        partsGrid.Columns.Add(new DataGridViewCheckBoxColumn
        {
            HeaderText = AppLoc.T("Зерк.", "Mirr."),
            Width = 48
        });

        partsGrid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (partsGrid.IsCurrentCellDirty && partsGrid.CurrentCell?.ColumnIndex == 3)
                partsGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        partsGrid.CellValueChanged += (_, e) =>
        {
            if (syncingGrid || e.RowIndex < 0 || e.RowIndex >= parts.Count) return;
            if (e.ColumnIndex == 2)
            {
                var raw = partsGrid.Rows[e.RowIndex].Cells[2].Value?.ToString();
                if (int.TryParse(raw, out int q) && q >= 1 && q <= 10000)
                {
                    if (parts[e.RowIndex].Quantity != q)
                    {
                        ClearKitAppliedState();
                        parts[e.RowIndex] = parts[e.RowIndex] with { Quantity = q };
                        session.ClearLayout("quantity", AppLoc.T($"Количество «{parts[e.RowIndex].Name}»: {q}", $"Quantity \"{parts[e.RowIndex].Name}\": {q}"));
                        preview.ClearHistory();
                        UpdateView();
                    }
                }
                else
                {
                    syncingGrid = true;
                    partsGrid.Rows[e.RowIndex].Cells[2].Value = parts[e.RowIndex].Quantity.ToString();
                    syncingGrid = false;
                }
            }
            else if (e.ColumnIndex == 3)
            {
                bool allow = partsGrid.Rows[e.RowIndex].Cells[3].Value is true;
                SetPartMirrorPermission(e.RowIndex, allow);
            }
        };

        var ctx = new ContextMenuStrip();
        ctx.Items.Add(AppLoc.T("Найти на листах", "Find on sheets"), null, (_, _) => HighlightSelectedPartOnSheets(zoomToFit: true));
        ctx.Items.Add(AppLoc.T("Материал и толщина...", "Material & thickness..."), null, (_, _) => EditSelectedPartMaterial());
        ctx.Items.Add(new ToolStripSeparator());
        ctx.Items.Add(AppLoc.T("Настроить слои...", "Configure layers..."), null, (_, _) => EditLayers());
        ctx.Items.Add(AppLoc.T("Объединить одинаковые детали", "Merge identical parts"), null, (_, _) => ConsolidateIdenticalParts());
        ctx.Items.Add(AppLoc.T("Разрешить зеркало для всех", "Allow mirror for all"), null, (_, _) => SetAllMirrorPermissions(true));
        ctx.Items.Add(AppLoc.T("Запретить зеркало для всех", "Disable mirror for all"), null, (_, _) => SetAllMirrorPermissions(false));
        ctx.Items.Add(new ToolStripSeparator());
        ctx.Items.Add(AppLoc.T("Удалить деталь", "Delete part"), null, (_, _) => RemoveSelectedPart());
        partsGrid.ContextMenuStrip = ctx;

        partsGrid.SelectionChanged += (_, _) =>
        {
            if (!syncingGrid && partsGrid.Focused)
                HighlightSelectedPartOnSheets(zoomToFit: false);
        };
        partsGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0)
                HighlightSelectedPartOnSheets(zoomToFit: true);
        };
    }

    private void EditSelectedPartMaterial()
    {
        int index = SelectedPartIndex;
        if (index < 0 || index >= parts.Count) return;
        var old = parts[index];
        using var dialog = new PartMaterialForm(old.Name, old.Material, old.ThicknessMm);
        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.Material)) return;
        parts[index] = old with { Material = dialog.Material, ThicknessMm = dialog.ThicknessMm };
        CarryKitBaseOnReplace(old, parts[index]);
        defaultMaterialParts.Remove(parts[index]);
        if (result != null && result.Sheets.SelectMany(x => x.Placements).Any(x => ReferenceEquals(x.Part, old)))
        {
            session.ClearLayout("material", AppLoc.T($"Изменён материал или толщина «{old.Name}»", $"Updated material or thickness of \"{old.Name}\""));
            preview.ClearHistory();
        }
        UpdateView();
    }

    private void HighlightSelectedPartOnSheets(bool zoomToFit)
    {
        int idx = SelectedPartIndex;
        if (idx < 0 || idx >= parts.Count || result == null) return;
        var part = parts[idx];
        var perSheet = new List<string>();
        int firstSheetWithPart = -1;
        for (int s = 0; s < result.Sheets.Count; s++)
        {
            int c = result.Sheets[s].Placements.Count(p => ReferenceEquals(p.Part, part));
            if (c > 0)
            {
                if (firstSheetWithPart < 0) firstSheetWithPart = s;
                perSheet.Add(AppLoc.T($"Лист {s + 1}: {c} шт.", $"Sheet {s + 1}: {c} pcs"));
            }
        }
        if (firstSheetWithPart < 0)
        {
            preview.SelectByPart(part);
            status.Text = AppLoc.T($"Деталь «{part.Name}» не найдена на листах раскладки.", $"Part \"{part.Name}\" was not found on layout sheets.");
            return;
        }
        int onCurrent = currentSheet < result.Sheets.Count
            ? result.Sheets[currentSheet].Placements.Count(p => ReferenceEquals(p.Part, part))
            : 0;
        if (onCurrent == 0)
        {
            currentSheet = firstSheetWithPart;
            preview.Sheet = currentSheet;
            UpdateSheetThumbnailSelection();
        }
        int found = preview.SelectByPart(part);
        if (zoomToFit && found > 0) preview.FitSelection();
        status.Text = AppLoc.T($"Найдено «{part.Name}»: {string.Join(", ", perSheet)}.", $"Found \"{part.Name}\": {string.Join(", ", perSheet)}.");
    }

    private void SetPartMirrorPermission(int index, bool allow)
    {
        if (index < 0 || index >= parts.Count) return;
        var oldPart = parts[index];
        session.SetMirrorPermission(index, allow);
        var updated = parts[index];
        CarryKitBaseOnReplace(oldPart, updated);
        preview.ClearHistory();
        UpdateView();
        syncingGrid = true;
        if (index < partsGrid.RowCount)
            partsGrid.Rows[index].Cells[3].Value = updated.AllowAutoMirror;
        syncingGrid = false;
        status.Text = updated.AllowAutoMirror
            ? AppLoc.T($"Зеркальный вариант разрешён для «{updated.Name}».", $"Mirroring enabled for \"{updated.Name}\".")
            : AppLoc.T($"Зеркальный вариант запрещён для «{updated.Name}».", $"Mirroring disabled for \"{updated.Name}\".");
    }

    private void SetAllMirrorPermissions(bool allow)
    {
        if (parts.Count == 0) return;
        var oldParts = parts.ToArray();
        session.SetMirrorPermissionAll(allow);
        for (int i = 0; i < oldParts.Length && i < parts.Count; i++)
            CarryKitBaseOnReplace(oldParts[i], parts[i]);
        preview.ClearHistory();
        UpdateList(SelectedPartIndex);
        UpdateView();
        status.Text = allow
            ? AppLoc.T("Зеркалирование разрешено для всех деталей.", "Mirroring enabled for all parts.")
            : AppLoc.T("Зеркалирование запрещено для всех деталей.", "Mirroring disabled for all parts.");
    }

    private void RemoveSelectedPart()
    {
        int idx = SelectedPartIndex;
        if (idx < 0 || idx >= parts.Count) return;
        var removed = parts[idx];
        string name = removed.Name;
        parts.RemoveAt(idx);
        layerMaps.RemoveAt(idx);
        kitBaseQuantities.Remove(removed);
        if (parts.Count == 0) ClearKitAppliedState();
        session.ClearLayout("remove-part", AppLoc.T($"Удалена деталь «{name}»", $"Removed part \"{name}\""));
        ClearKitAppliedState();
        preview.ClearHistory();
        UpdateList();
        UpdateView();
    }

    private int SelectedPartIndex => partsGrid.SelectedRows.Count > 0 ? partsGrid.SelectedRows[0].Index : -1;

    private void BuildRightPanel(SplitterPanel panel)
    {
        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(4, 0, 4, 0) };
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 168));
        proposalRow = new RowStyle(SizeType.Absolute, 0);
        right.RowStyles.Add(proposalRow);
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        panel.Controls.Add(right);

        proposalBar = new Panel
        {
            Dock = DockStyle.Fill,
            Visible = false,
            BackColor = Color.FromArgb(255, 244, 214),
            Padding = new Padding(8, 4, 8, 4)
        };
        proposalLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(90, 70, 20)
        };
        var proposalButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            WrapContents = false
        };
        var applyButton = new Button
        {
            Text = AppLoc.T("Применить", "Apply"),
            AutoSize = true,
            Height = 28,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(25, 117, 94),
            ForeColor = Color.White,
            Margin = new Padding(2, 2, 6, 2)
        };
        applyButton.Click += (_, _) => ApplyProposal();
        var rejectButton = new Button
        {
            Text = AppLoc.T("Отклонить", "Reject"),
            AutoSize = true,
            Height = 28,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(150, 80, 70),
            ForeColor = Color.White,
            Margin = new Padding(2)
        };
        rejectButton.Click += (_, _) => workspace.RejectPending(AppLoc.T("Оператор отклонил предложение.", "Operator rejected the proposal."));
        proposalButtons.Controls.Add(applyButton);
        proposalButtons.Controls.Add(rejectButton);
        proposalBar.Controls.Add(proposalLabel);
        proposalBar.Controls.Add(proposalButtons);
        right.Controls.Add(proposalBar, 0, 0);
        right.SetColumnSpan(proposalBar, 2);

        right.Controls.Add(preview, 0, 1);
        right.Controls.Add(sheetActionsPanel, 0, 2);

        var sheetsSidebarBorder = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(208, 219, 228),
            Padding = new Padding(1, 0, 0, 0),
            Margin = new Padding(4, 0, 0, 0)
        };
        var sheetsSidebar = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(242, 246, 249) };
        sheetsSidebar.Controls.Add(sheetThumbnailsPanel);
        sheetsSidebar.Controls.Add(sheetsHeaderLabel);
        sheetsSidebarBorder.Controls.Add(sheetsSidebar);
        right.Controls.Add(sheetsSidebarBorder, 1, 1);
        right.SetRowSpan(sheetsSidebarBorder, 2);

        busyControls.AddRange(new Control[] { preview, addSheetButton });

        addSheetHost.Controls.Add(addSheetButton);
        new ToolTip().SetToolTip(addSheetButton, AppLoc.T("Добавить новый лист", "Add new sheet"));
        addSheetButton.Click += (_, _) => { if (result != null) preview.CreateSheet(); };

        preview.ConfirmMirror = () =>
        {
            if (manualMirrorCheck.Checked) return true;
            if (MessageBox.Show(this,
                AppLoc.T("Зеркалирование меняет сторону детали. Включить режим ручного зеркалирования и отразить выбранное?", "Mirroring changes the side of the part. Enable manual mirroring mode and mirror selection?"),
                AppLoc.T("Зеркальное отражение", "Mirror"), MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return false;
            manualMirrorCheck.Checked = true;
            return true;
        };
        preview.FocusPartInList = part =>
        {
            int idx = parts.FindIndex(p => ReferenceEquals(p, part));
            if (idx < 0 || idx >= partsGrid.RowCount) return;
            syncingGrid = true;
            try
            {
                partsGrid.ClearSelection();
                partsGrid.Rows[idx].Selected = true;
                partsGrid.CurrentCell = partsGrid.Rows[idx].Cells[1];
                if (idx >= 0) partsGrid.FirstDisplayedScrollingRowIndex = Math.Max(0, idx - 2);
            }
            finally { syncingGrid = false; }
        };

        sheetActionsPanel.Controls.Add(new Label
        {
            Text = AppLoc.T("Рамка → внутри · рамка ← пересечение · Ctrl+щелчок · ПКМ — меню детали · Ctrl+Z отмена", "Box → inside · Box ← crossing · Ctrl+click · Right-click — part menu · Ctrl+Z undo"),
            AutoSize = true,
            ForeColor = Color.FromArgb(100, 115, 128),
            Font = new Font("Segoe UI", 8.5f),
            Margin = new Padding(2, 4, 0, 0)
        });

        RefreshSheetThumbnails(result);
    }

    private NestingResult? ResolveShownLayout() =>
        activeOptimization != null
            ? activeLiveLayout
            : (workspace.Pending != null && showingProposalPreview ? workspace.Pending.Layout : result);

    private void SelectSheetFromThumbnail(int sheetIdx)
    {
        var shownLayout = ResolveShownLayout();
        int maxSheet = Math.Max(0, (shownLayout?.Sheets.Count ?? 1) - 1);
        currentSheet = Math.Clamp(sheetIdx, 0, maxSheet);
        if (activeOptimization != null || (workspace.Pending != null && showingProposalPreview))
        {
            if (shownLayout != null)
            {
                preview.Data = shownLayout;
                preview.Sheet = currentSheet;
                preview.Invalidate();
            }
            UpdateSheetThumbnailSelection();
            if (activeOptimization == null && webActive && webReady)
            {
                pendingFitSheet = true;
                SendWebState();
            }
            return;
        }
        UpdateView();
    }

    private void RefreshSheetThumbnails(NestingResult? layout)
    {
        int count = Math.Max(1, layout?.Sheets.Count ?? 0);
        sheetsHeaderLabel.Text = layout != null
            ? AppLoc.T($"Листы ({layout.Sheets.Count})", $"Sheets ({layout.Sheets.Count})")
            : AppLoc.T("Листы (1)", "Sheets (1)");

        var cards = sheetThumbnailsPanel.Controls.OfType<SheetThumbnailCard>().ToList();
        while (cards.Count > count)
        {
            var old = cards[^1];
            cards.RemoveAt(cards.Count - 1);
            sheetThumbnailsPanel.Controls.Remove(old);
            old.Dispose();
        }
        while (cards.Count < count)
        {
            var card = new SheetThumbnailCard();
            card.Click += (_, _) => SelectSheetFromThumbnail(card.SheetIndex);
            card.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) ShowSheetThumbnailContextMenu(card, e.Location); };
            cards.Add(card);
            sheetThumbnailsPanel.Controls.Add(card);
        }

        if (!sheetThumbnailsPanel.Controls.Contains(addSheetHost))
            sheetThumbnailsPanel.Controls.Add(addSheetHost);
        sheetThumbnailsPanel.Controls.SetChildIndex(addSheetHost, sheetThumbnailsPanel.Controls.Count - 1);
        addSheetButton.Enabled = layout != null && activeOptimization == null;

        int safeCurrent = Math.Clamp(currentSheet, 0, count - 1);
        for (int i = 0; i < count; i++)
            cards[i].SetContent(i, layout, i == safeCurrent, uiSettings.ColorByPart, parts, thumbnailShapeCache);
    }

    private void UpdateSheetThumbnailSelection()
    {
        int count = sheetThumbnailsPanel.Controls.OfType<SheetThumbnailCard>().Count();
        int safeCurrent = Math.Clamp(currentSheet, 0, Math.Max(0, count - 1));
        foreach (var card in sheetThumbnailsPanel.Controls.OfType<SheetThumbnailCard>())
            card.SetSelected(card.SheetIndex == safeCurrent);
    }

    private void ShowSheetThumbnailContextMenu(SheetThumbnailCard card, Point location)
    {
        var shownLayout = activeOptimization != null ? activeLiveLayout : result;
        int sheetIdx = card.SheetIndex;
        if (shownLayout == null || sheetIdx < 0 || sheetIdx >= shownLayout.Sheets.Count) return;

        bool busy = activeOptimization != null;
        bool inReview = workspace.Pending != null;
        var targetSheet = shownLayout.Sheets[sheetIdx];

        var menu = new ContextMenuStrip();
        menu.Closed += (_, _) =>
        {
            if (!IsDisposed) BeginInvoke(new Action(menu.Dispose));
            else menu.Dispose();
        };

        menu.Items.Add(new ToolStripMenuItem(AppLoc.T($"Лист {sheetIdx + 1} · {targetSheet.Placements.Count} дет.", $"Sheet {sheetIdx + 1} · {targetSheet.Placements.Count} pcs")) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Оптимизировать этот лист", "Optimize this sheet"), null, async (_, _) =>
        {
            SelectSheetFromThumbnail(sheetIdx);
            await OptimizeCurrentSheetAsync();
        })
        { Enabled = !busy && !inReview && result != null && targetSheet.Placements.Count >= 2 });

        menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Экспорт DXF...", "Export DXF..."), null, (_, _) => ExportSingleSheet(sheetIdx))
        { Enabled = !busy && result != null && targetSheet.Placements.Count > 0 });
        menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Экспорт RayTools (.nsp)...", "Export RayTools (.nsp)..."), null, (_, _) => ExportSingleSheetNsp(sheetIdx))
        { Enabled = !busy && result != null && targetSheet.Placements.Count > 0 });
        menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Экспорт LaserCAD (.pwj5)...", "Export LaserCAD (.pwj5)..."), null, (_, _) => ExportSingleSheetPwj5(sheetIdx))
        { Enabled = !busy && result != null && targetSheet.Placements.Count > 0 });

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem(AppLoc.T("Удалить лист", "Delete sheet"), null, (_, _) => DeleteSheetFromSidebar(sheetIdx))
        { Enabled = !busy && !inReview && result != null && result.Sheets.Count > 1 });

        menu.Show(card, location);
    }

    private void ExportSingleSheet(int sheetIdx)
    {
        if (result == null || sheetIdx < 0 || sheetIdx >= result.Sheets.Count) return;
        if (!LayoutSafety.Validate(result, sheetIdx, out string reason))
        {
            MessageBox.Show(this, AppLoc.T("Небезопасная раскладка: ", "Unsafe layout: ") + reason,
                AppLoc.T($"Экспорт Листа {sheetIdx + 1}", $"Export Sheet {sheetIdx + 1}"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T($"Экспорт Листа {sheetIdx + 1} в DXF", $"Export Sheet {sheetIdx + 1} to DXF"),
            Filter = AppLoc.T("DXF карты раскроя (*.dxf)|*.dxf", "DXF nesting layouts (*.dxf)|*.dxf"),
            DefaultExt = "dxf",
            FileName = AppLoc.IsEnglish
                ? $"ConsystoNest_{DateTime.Now:yyyyMMdd_HHmmss}_Sheet{sheetIdx + 1}.dxf"
                : $"ConsystoNest_{DateTime.Now:yyyyMMdd_HHmmss}_Лист{sheetIdx + 1}.dxf"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            DxfSheetWriter.Export(result, sheetIdx, dlg.FileName, uiSettings.ToNumberingOptions(), parts, uiSettings.ToRemnantCutOptions());
            NotifyExportCompleted(
                AppLoc.T($"Экспортирован Лист {sheetIdx + 1}: {dlg.FileName}", $"Exported Sheet {sheetIdx + 1}: {dlg.FileName}"),
                AppLoc.T($"Экспорт Листа {sheetIdx + 1}", $"Export Sheet {sheetIdx + 1}"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, AppLoc.T($"Экспорт Листа {sheetIdx + 1}", $"Export Sheet {sheetIdx + 1}"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExportSingleSheetNsp(int sheetIdx)
    {
        if (result == null || sheetIdx < 0 || sheetIdx >= result.Sheets.Count) return;
        if (!LayoutSafety.Validate(result, sheetIdx, out string reason))
        {
            MessageBox.Show(this, AppLoc.T("Небезопасная раскладка: ", "Unsafe layout: ") + reason,
                AppLoc.T($"Экспорт Листа {sheetIdx + 1}", $"Export Sheet {sheetIdx + 1}"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T($"Экспорт Листа {sheetIdx + 1} в RayTools (.nsp)", $"Export Sheet {sheetIdx + 1} to RayTools (.nsp)"),
            Filter = AppLoc.T("Проект RayTools (*.nsp)|*.nsp", "RayTools project (*.nsp)|*.nsp"),
            DefaultExt = "nsp",
            AddExtension = true,
            FileName = AppLoc.IsEnglish
                ? $"ConsystoNest_{DateTime.Now:yyyyMMdd_HHmmss}_Sheet{sheetIdx + 1}.nsp"
                : $"ConsystoNest_{DateTime.Now:yyyyMMdd_HHmmss}_Лист{sheetIdx + 1}.nsp"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
            var nspOpts = new NspExportOptions(uiSettings.ToLaserCamOptions());
            NspSheetWriter.Export(result, sheetIdx, dlg.FileName, uiSettings.ToNumberingOptions(), parts, nspOpts, uiSettings.ToRemnantCutOptions());
            NotifyExportCompleted(
                AppLoc.T($"Экспортирован Лист {sheetIdx + 1} (RayTools): {dlg.FileName}", $"Exported Sheet {sheetIdx + 1} (RayTools): {dlg.FileName}"),
                AppLoc.T("Экспорт RayTools (.nsp)", "RayTools Export (.nsp)"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, AppLoc.T("Экспорт NSP", "Export NSP"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExportSingleSheetPwj5(int sheetIdx)
    {
        if (result == null || sheetIdx < 0 || sheetIdx >= result.Sheets.Count) return;
        if (!LayoutSafety.Validate(result, sheetIdx, out string reason))
        {
            MessageBox.Show(this, AppLoc.T("Небезопасная раскладка: ", "Unsafe layout: ") + reason,
                AppLoc.T($"Экспорт Листа {sheetIdx + 1}", $"Export Sheet {sheetIdx + 1}"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T($"Экспорт Листа {sheetIdx + 1} в LaserCAD (.pwj5)", $"Export Sheet {sheetIdx + 1} to LaserCAD (.pwj5)"),
            Filter = AppLoc.T("Проект LaserCAD (*.pwj5)|*.pwj5", "LaserCAD project (*.pwj5)|*.pwj5"),
            DefaultExt = "pwj5",
            AddExtension = true,
            FileName = AppLoc.IsEnglish
                ? $"ConsystoNest_{DateTime.Now:yyyyMMdd_HHmmss}_Sheet{sheetIdx + 1}.pwj5"
                : $"ConsystoNest_{DateTime.Now:yyyyMMdd_HHmmss}_Лист{sheetIdx + 1}.pwj5"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
            Pwj5SheetWriter.Export(result, sheetIdx, dlg.FileName, uiSettings.ToNumberingOptions(), parts, uiSettings.ToPwj5Options(), uiSettings.ToRemnantCutOptions());
            NotifyExportCompleted(
                AppLoc.T($"Экспортирован Лист {sheetIdx + 1} (LaserCAD): {dlg.FileName}", $"Exported Sheet {sheetIdx + 1} (LaserCAD): {dlg.FileName}"),
                AppLoc.T("Экспорт LaserCAD (.pwj5)", "LaserCAD Export (.pwj5)"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, AppLoc.T("Экспорт PWJ5", "Export PWJ5"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void DeleteSheetFromSidebar(int sheetIdx, bool skipConfirm = false)
    {
        if (result == null || result.Sheets.Count <= 1 || sheetIdx < 0 || sheetIdx >= result.Sheets.Count)
            return;

        var sheetToRemove = result.Sheets[sheetIdx];
        if (sheetToRemove.Placements.Count == 0)
        {
            if (preview.DeleteSheet(sheetIdx))
                UpdateView();
            return;
        }

        int destIdx = sheetIdx > 0 ? sheetIdx - 1 : 1;
        if (!skipConfirm)
        {
            var res = MessageBox.Show(this,
                AppLoc.T(
                    $"На Листе {sheetIdx + 1} размещено деталей: {sheetToRemove.Placements.Count}.\n" +
                    $"Перенести их на Лист {destIdx + 1} и удалить Лист {sheetIdx + 1}?",
                    $"Sheet {sheetIdx + 1} contains {sheetToRemove.Placements.Count} part(s).\n" +
                    $"Move them to Sheet {destIdx + 1} and delete Sheet {sheetIdx + 1}?"),
                AppLoc.T("Удаление листа", "Delete sheet"), MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (res != DialogResult.Yes) return;
        }

        if (preview.DeleteSheet(sheetIdx, destIdx))
            UpdateView();
    }

    private void RefreshPresetSelector()
    {
        syncingSheetControls = true;
        try
        {
            presetSelector.Items.Clear();
            foreach (var p in uiSettings.SheetPresets)
                presetSelector.Items.Add(p.Name);
            presetSelector.Items.Add(AppLoc.T("Свой размер...", "Custom size..."));
            SyncPresetSelectionToCurrentSize();
        }
        finally { syncingSheetControls = false; }
    }

    private void SyncPresetSelectionToCurrentSize()
    {
        bool prev = syncingSheetControls;
        syncingSheetControls = true;
        try
        {
            double w = (double)width.Value, h = (double)height.Value;
            int idx = uiSettings.SheetPresets.FindIndex(p =>
                Math.Abs(p.WidthMm - w) < 0.5 && Math.Abs(p.HeightMm - h) < 0.5);
            presetSelector.SelectedIndex = idx >= 0 ? idx : uiSettings.SheetPresets.Count;
        }
        finally { syncingSheetControls = prev; }
    }

    private void OnSheetOptionsChanged()
    {
        SyncSingleStockGroupFromGlobalControls();
        if (result != null)
        {
            session.ClearLayout("sheet-options", AppLoc.T("Изменены параметры листа", "Sheet parameters changed"));
            preview.ClearHistory();
            UpdateView();
            status.Text = AppLoc.T("Параметры листа изменены — пересчитайте раскладку.", "Sheet parameters changed — recalculate layout.");
        }
    }

    internal StockGroupConfig GetOrCreateStockConfig(string material, double thicknessMm)
    {
        string key = StockGroupConfig.MakeKey(material, thicknessMm);
        if (stockGroupConfigs.TryGetValue(key, out var existing))
            return existing;

        var (recGap, recMargin) = uiSettings.AutoGapMarginByThickness && thicknessMm > 0
            ? LaserGapMarginRecommendations.Recommend(thicknessMm)
            : ((double)gap.Value, (double)margin.Value);

        int rot = angleSelector.SelectedIndex switch { 1 => 45, 2 => 30, 3 => 15, 4 => 1, _ => 90 };
        var created = new StockGroupConfig
        {
            Key = key,
            Material = string.IsNullOrWhiteSpace(material) ? uiSettings.DefaultMaterial : material.Trim(),
            ThicknessMm = Math.Round(thicknessMm, 3),
            WidthMm = (double)width.Value,
            HeightMm = (double)height.Value,
            GapMm = recGap,
            MarginMm = recMargin,
            AutoGapMargin = uiSettings.AutoGapMarginByThickness,
            RotationStepDeg = rot,
            Corner = uiSettings.DefaultPackingCorner
        };
        stockGroupConfigs[key] = created;
        return created;
    }

    internal void SyncStockConfigsFromParts()
    {
        foreach (var p in parts)
        {
            if (IsUnspecifiedMaterial(p.Material) || p.ThicknessMm <= 0) continue;
            GetOrCreateStockConfig(p.Material, p.ThicknessMm);
        }
    }

    private void SyncSingleStockGroupFromGlobalControls()
    {
        var resolvedGroups = parts
            .Where(p => !IsUnspecifiedMaterial(p.Material) && p.ThicknessMm > 0)
            .Select(p => StockGroupConfig.MakeKey(p.Material, p.ThicknessMm))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (resolvedGroups.Count == 1 && stockGroupConfigs.TryGetValue(resolvedGroups[0], out var cfg))
        {
            cfg.WidthMm = (double)width.Value;
            cfg.HeightMm = (double)height.Value;
            cfg.GapMm = (double)gap.Value;
            cfg.MarginMm = (double)margin.Value;
            cfg.AutoGapMargin = uiSettings.AutoGapMarginByThickness && !manualGapMarginOverride;
        }
    }

    internal NestingOptions ResolveOptionsForGroup(string material, double thicknessMm)
    {
        if (IsUnspecifiedMaterial(material) || thicknessMm <= 0)
            return CurrentOptions();
        return GetOrCreateStockConfig(material, thicknessMm).ToNestingOptions();
    }

    internal IrregularNestingSettings ResolveSettingsForGroup(string material, double thicknessMm, IrregularNestingSettings baseSettings)
    {
        if (IsUnspecifiedMaterial(material) || thicknessMm <= 0)
            return baseSettings;
        var cfg = GetOrCreateStockConfig(material, thicknessMm);
        return baseSettings with
        {
            RotationStepDegrees = cfg.RotationStepDeg,
            CornerPreference = cfg.Corner
        };
    }

    internal void ApplyWindowLanguage()
    {
        Text = AppLoc.T("Consysto Nesting — контурный раскрой", "Consysto Nesting — Contour Nesting");
        manualMirrorCheck.Text = AppLoc.T("Зерк.", "Mirror");
        RefreshPresetSelector();
        RefreshSheetThumbnails(activeLiveLayout ?? result);
    }

    private void OpenSettings()
    {
        using var dlg = new SettingsForm(uiSettings);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            ApplyWindowLanguage();
            preview.ColorByPart = uiSettings.ColorByPart;
            if (colorBtn != null) colorBtn.Checked = uiSettings.ColorByPart;
            preview.Invalidate();
            if (webActive && webReady) SendWebState();
        }
    }

    private NestingOptions CurrentOptions() => new((double)width.Value, (double)height.Value, (double)gap.Value, (double)margin.Value);

    internal bool TryApplyAutoGapMargin(bool force, out double appliedThicknessMm)
    {
        appliedThicknessMm = 0;
        if (!uiSettings.AutoGapMarginByThickness) return false;
        if (manualGapMarginOverride && !force) return false;

        double thk = LaserGapMarginRecommendations.ResolveDominantThicknessMm(parts, result, currentSheet);
        if (thk <= 0)
        {
            if (!force) return false;
            thk = 3.0;
        }

        var (recGap, recMargin) = LaserGapMarginRecommendations.Recommend(thk);
        appliedThicknessMm = thk;
        manualGapMarginOverride = false;

        bool changed = Math.Abs((double)gap.Value - recGap) > 1e-4 || Math.Abs((double)margin.Value - recMargin) > 1e-4;
        if (!changed) return false;

        syncingSheetControls = true;
        try
        {
            gap.Value = (decimal)Math.Clamp(recGap, (double)gap.Minimum, (double)gap.Maximum);
            margin.Value = (decimal)Math.Clamp(recMargin, (double)margin.Minimum, (double)margin.Maximum);
        }
        finally { syncingSheetControls = false; }
        return true;
    }

    private bool CanExport()
    {
        return result != null && !preview.HasPendingCut &&
            result.TotalCount == parts.Sum(p => p.Quantity) &&
            result.Sheets.Any(sh => sh.Placements.Count > 0 || sh.Graphics.Count > 0) &&
            LayoutSafety.ValidateAll(result, out _);
    }

    internal void EnsureEditableLayout()
    {
        if (result != null && result.Sheets.Count > 0) return;
        var empty = new NestingResult { Options = CurrentOptions() };
        empty.Sheets.Add(new NestingSheet { Index = 0 });
        session.AdoptLayout(empty, "canvas-init", AppLoc.T("Создан пустой лист для редактирования", "Created empty sheet for editing"));
        currentSheet = 0;
        preview.Data = result;
        preview.Sheet = 0;
        preview.Revalidate();
        RefreshSheetThumbnails(result);
    }

    internal void AddEmbeddedPart(PartDefinition part, bool placeOnCurrentSheet)
    {
        var map = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase);
        if (part.Geometry.Elements.Any(e => e.Layer == "CUT")) map["CUT"] = LayerOperation.Cut;
        if (part.Geometry.Elements.Any(e => e.Layer == "ENGRAVE")) map["ENGRAVE"] = LayerOperation.Engrave;
        parts.Add(part);
        layerMaps.Add(map);
        if (lastAppliedKitCount > 0) kitBaseQuantities[part] = part.Quantity;
        if (placeOnCurrentSheet)
        {
            EnsureEditableLayout();
            var sheet = result!.Sheets[Math.Clamp(currentSheet, 0, result.Sheets.Count - 1)];
            double ox = result.Options.MarginMm;
            double oy = result.Options.MarginMm;
            for (int k = 1; k <= part.Quantity; k++)
                sheet.Placements.Add(new NestingPlacement(part, k, ox + (k - 1) * (part.Bounds.Width + result.Options.GapMm), oy, sheet.Index));
            preview.Revalidate();
        }
        else
        {
            session.ClearLayout("add-part", AppLoc.T($"Добавлена фигура «{part.Name}» ({part.Quantity} шт.)", $"Added shape \"{part.Name}\" ({part.Quantity} pcs)"));
            preview.ClearHistory();
        }
        UpdateList(parts.Count - 1);
        UpdateView();
    }

    internal void OpenHelpManual()
    {
        try
        {
            string helpDir = Path.Combine(AppContext.BaseDirectory, "Help");
            string localized = Path.Combine(helpDir, AppLoc.IsEnglish ? "Consysto-Nesting-Help-en.html" : "Consysto-Nesting-Help.html");
            string fallback = Path.Combine(helpDir, "Consysto-Nesting-Help.html");
            string? helpPath = File.Exists(localized) ? localized : (File.Exists(fallback) ? fallback : null);
            if (helpPath != null)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(helpPath) { UseShellExecute = true });
                return;
            }
            string helpUrl = AppLoc.IsEnglish ? "https://consysto.pro/en/nesting.html" : "https://consysto.pro/nesting.html";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(helpUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            string msg = AppLoc.T("Не удалось открыть справку: ", "Failed to open help manual: ") + ex.Message;
            status.Text = msg;
            if (webActive && webReady) SendWebToast(msg);
        }
    }

    private void MainFormKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F1) { OpenHelpManual(); e.Handled = true; e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.Z && result != null && !partsGrid.IsCurrentCellInEditMode &&
            !width.ContainsFocus && !height.ContainsFocus && !gap.ContainsFocus && !margin.ContainsFocus)
        { preview.Undo(); e.Handled = true; e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.C && preview.SelectionCount > 0)
        { preview.CopySelection(); e.Handled = true; e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.X && preview.SelectionCount > 0)
        { preview.CutSelection(); e.Handled = true; e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.V && result != null)
        { preview.PasteSelection(); e.Handled = true; e.SuppressKeyPress = true; return; }
        if (!preview.ContainsFocus) return;
        if (e.Control && e.KeyCode == Keys.A) { preview.SelectAll(); e.Handled = true; e.SuppressKeyPress = true; return; }
        if (e.KeyCode is Keys.Q or Keys.E)
        {
            preview.RotateSelected((e.KeyCode == Keys.Q ? 1 : -1) * (e.Shift ? 1 : 15));
            e.Handled = true; e.SuppressKeyPress = true; return;
        }
        double delta = e.Shift ? 0.1 : 1;
        bool moved = e.KeyCode switch
        {
            Keys.Left => preview.MoveSelected(-delta, 0),
            Keys.Right => preview.MoveSelected(delta, 0),
            Keys.Up => preview.MoveSelected(0, delta),
            Keys.Down => preview.MoveSelected(0, -delta),
            _ => false
        };
        if (moved || e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
        { e.Handled = true; e.SuppressKeyPress = true; }
    }

    void NewProject() => ClearProject(skipConfirm: false);

    void ClearProject(bool skipConfirm)
    {
        if (parts.Count == 0 && result == null) return;
        if (!skipConfirm && MessageBox.Show(this, AppLoc.T("Очистить все детали и текущую раскладку?", "Clear all parts and the current layout?"), AppLoc.T("Новый проект", "New project"),
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        session.ClearAll(AppLoc.T("Новый проект", "New project"));
        defaultMaterialParts.Clear();
        stockGroupConfigs.Clear();
        manualGapMarginOverride = false;
        ClearKitAppliedState();
        webStateBuilder.ClearAllCaches();
        thumbnailShapeCache.Clear();
        preview.ClearRenderCaches();
        currentSheet = 0;
        ClearKitAppliedState();
        preview.ClearHistory();
        UpdateList();
        UpdateView();
        MarkProjectClean();
        status.Text = AppLoc.T("Создан новый пустой проект.", "Created new empty project.");
        if (webActive && webReady) SendWebState();
    }

    void ImportDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Filter = AppLoc.T("Поддерживаемые детали (*.dxf;*.ipt)|*.dxf;*.ipt|DXF (*.dxf)|*.dxf|Inventor (*.ipt)|*.ipt", "Supported parts (*.dxf;*.ipt)|*.dxf;*.ipt|DXF (*.dxf)|*.dxf|Inventor (*.ipt)|*.ipt"),
            Multiselect = true,
            Title = AppLoc.T("Импорт деталей", "Import parts")
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) _ = ImportFilesInteractiveAsync(dlg.FileNames);
    }

    void ImportFiles(IEnumerable<string> paths)
    {
        var errors = new List<string>(); int added = 0, merged = 0;
        Dictionary<string, LayerOperation>? sharedMappings = null;
        foreach (var file in paths)
        {
            try
            {
                var inspection = DxfLayerMapping.Inspect(file, uiSettings.SoftDxfImport);
                Dictionary<string, LayerOperation> layerMap;
                if (uiSettings.MergeAllDxfLayersToCut || inspection.Layers.Count == 1)
                {
                    layerMap = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase);
                    foreach (var l in inspection.Layers)
                        layerMap[l.Name] = LayerOperation.Cut;
                }
                else if (sharedMappings != null && inspection.Layers.Count == sharedMappings.Count &&
                    inspection.Layers.All(x => sharedMappings.ContainsKey(x.Name)))
                    layerMap = new Dictionary<string, LayerOperation>(sharedMappings, StringComparer.OrdinalIgnoreCase);
                else
                {
                    using var mappingForm = new LayerMappingForm(inspection, null, uiSettings.ContourStitchToleranceMm, uiSettings.SoftDxfImport);
                    if (mappingForm.ShowDialog(this) != DialogResult.OK) continue;
                    layerMap = new Dictionary<string, LayerOperation>(mappingForm.Assignments, StringComparer.OrdinalIgnoreCase);
                    if (mappingForm.ApplyForBatch)
                        sharedMappings = new Dictionary<string, LayerOperation>(layerMap, StringComparer.OrdinalIgnoreCase);
                }
                var built = BuildPartForImport(inspection, 1, layerMap, uiSettings.ContourStitchToleranceMm, out _, uiSettings.SoftDxfImport);
                if (uiSettings.AutoParseFileNames)
                    built = FileNameMetadataParser.ApplyTo(built, file, uiSettings.FileNameTemplates);
                ApplyDefaultMaterialIfUnspecified(ref built);
                int matchIdx = uiSettings.MergeIdenticalPartsOnImport ? FindIdenticalPartIndex(built, uiSettings.DuplicateGeometryToleranceMm) : -1;
                if (matchIdx >= 0)
                {
                    ClearKitAppliedState();
                    parts[matchIdx] = parts[matchIdx] with { Quantity = parts[matchIdx].Quantity + built.Quantity };
                    merged++;
                }
                else
                {
                    parts.Add(built);
                    layerMaps.Add(layerMap);
                    if (lastAppliedKitCount > 0) kitBaseQuantities[built] = built.Quantity;
                    added++;
                }
            }
            catch (Exception ex) { errors.Add(Path.GetFileName(file) + ": " + ex.Message); }
        }
        if (added > 0 || merged > 0)
        {
            session.ClearLayout("import", AppLoc.T($"Импорт: новых {added}, объединено {merged}", $"Import: {added} new, {merged} merged"));
            TryApplyAutoGapMargin(force: false, out _);
        }
        preview.ClearHistory(); UpdateList(); UpdateView();
        status.Text = merged > 0
            ? AppLoc.T($"Импортировано: {added}, объединено с существующими: {merged}. Позиций: {parts.Count}.", $"Imported: {added}, merged with existing: {merged}. Items: {parts.Count}.")
            : AppLoc.T($"Импортировано: {added}. Всего деталей: {parts.Count}.", $"Imported: {added}. Total parts: {parts.Count}.");
        if (errors.Count > 0) MessageBox.Show(this, string.Join("\n", errors.Take(8)), AppLoc.T("Отклонённые файлы", "Rejected files"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    internal async Task HandleDroppedPathsAsync(IReadOnlyList<string> rawPaths, int expectedCount = 0)
    {
        if (IsDisposed) return;
        if (activeOptimization != null || preview.ReviewMode)
        {
            string busyMsg = AppLoc.T(
                "Дождитесь завершения текущей операции.",
                "Wait for the current operation to finish.");
            if (webActive && webReady) SendWebToast(busyMsg, "warn");
            else status.Text = busyMsg;
            return;
        }
        if (!LicenseManager.Unlocked)
        {
            if (webActive && webReady)
                PostWebObject(new { type = "openLicenseModal", message = LicenseManager.Describe() });
            return;
        }

        if (rawPaths.Count == 0)
        {
            if (expectedCount > 0)
            {
                string noPathMsg = AppLoc.T(
                    "Не удалось получить путь к перетащенным файлам. Откройте их через «＋ DXF».",
                    "Could not read local paths of dropped files. Use “＋ DXF” instead.");
                if (webActive && webReady) SendWebToast(noPathMsg, "warn");
                else status.Text = noPathMsg;
            }
            return;
        }

        var partFiles = new List<string>();
        var projectFiles = new List<string>();
        var seenPartFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string p;
            try { p = Path.GetFullPath(raw); }
            catch { continue; }

            if (Directory.Exists(p))
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(p)
                        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".dxf" or ".ipt")
                        .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    {
                        if (seenPartFiles.Add(f)) partFiles.Add(f);
                    }
                }
                catch { }
            }
            else if (File.Exists(p))
            {
                string ext = Path.GetExtension(p).ToLowerInvariant();
                if (ext is ".dxf" or ".ipt")
                {
                    if (seenPartFiles.Add(p)) partFiles.Add(p);
                }
                else if (ext is ".cnest" or ".lxds" or ".nsp" or ".pwj5")
                {
                    projectFiles.Add(p);
                }
            }
        }

        if (partFiles.Count > 0)
        {
            await ImportFilesInteractiveAsync(partFiles);
            return;
        }
        if (projectFiles.Count > 0)
        {
            LoadProjectFile(projectFiles[0]);
            return;
        }

        string unsupportedMsg = AppLoc.T(
            "Поддерживаются файлы .dxf, .ipt, .cnest, .lxds, .nsp, .pwj5 и папки с DXF.",
            "Supported files: .dxf, .ipt, .cnest, .lxds, .nsp, .pwj5 and folders with DXF.");
        if (webActive && webReady) SendWebToast(unsupportedMsg, "warn");
        else status.Text = unsupportedMsg;
    }

    private void ConsolidateIdenticalParts()
    {
        if (parts.Count < 2)
        {
            status.Text = AppLoc.T("Недостаточно деталей для объединения.", "Not enough parts to merge.");
            return;
        }

        var newParts = new List<PartDefinition>();
        var newMaps = new List<Dictionary<string, LayerOperation>>();
        var remap = new Dictionary<PartDefinition, (PartDefinition Master, int RotOffset)>(ReferenceEqualityComparer.Instance);
        int mergedCount = 0;

        for (int i = 0; i < parts.Count; i++)
        {
            var cur = parts[i];
            int matchIdx = -1;
            int matchRot = 0;
            for (int j = 0; j < newParts.Count; j++)
            {
                if (TryMatchGeometry(newParts[j], cur, uiSettings.DuplicateGeometryToleranceMm, out matchRot))
                {
                    matchIdx = j;
                    break;
                }
            }

            if (matchIdx >= 0)
            {
                var oldMaster = newParts[matchIdx];
                var updatedMaster = oldMaster with
                {
                    Quantity = oldMaster.Quantity + cur.Quantity,
                    AllowAutoMirror = oldMaster.AllowAutoMirror || cur.AllowAutoMirror
                };
                newParts[matchIdx] = updatedMaster;
                foreach (var k in remap.Where(kv => ReferenceEquals(kv.Value.Master, oldMaster)).Select(kv => kv.Key).ToList())
                    remap[k] = (updatedMaster, remap[k].RotOffset);
                remap[cur] = (updatedMaster, matchRot);
                mergedCount++;
            }
            else
            {
                newParts.Add(cur);
                newMaps.Add(layerMaps[i]);
                remap[cur] = (cur, 0);
            }
        }

        if (mergedCount == 0)
        {
            status.Text = AppLoc.T("Одинаковых деталей не обнаружено.", "No identical parts found.");
            return;
        }

        NestingResult? updatedLayout = null;
        if (result != null)
        {
            updatedLayout = new NestingResult { Options = result.Options };
            var instCounters = new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance);
            foreach (var sheet in result.Sheets)
            {
                var ns = new NestingSheet { Index = sheet.Index };
                foreach (var pl in sheet.Placements)
                {
                    var (master, rotOffset) = remap.TryGetValue(pl.Part, out var m) ? m : (pl.Part, 0);
                    instCounters.TryGetValue(master, out int idx);
                    idx++;
                    instCounters[master] = idx;
                    if (rotOffset == 0)
                    {
                        ns.Placements.Add(pl with { Part = master, Instance = idx });
                    }
                    else
                    {
                        var oldBox = PlacementGeometry.PlacedCutBounds(pl);
                        double newAngle = PlacementGeometry.Normalize(pl.RotationDegrees - rotOffset);
                        var trial = pl with { Part = master, Instance = idx, RotationDegrees = newAngle };
                        var newBox = PlacementGeometry.PlacedCutBounds(trial);
                        ns.Placements.Add(trial with
                        {
                            OriginX = trial.OriginX + (oldBox.MinX - newBox.MinX),
                            OriginY = trial.OriginY + (oldBox.MinY - newBox.MinY)
                        });
                    }
                }
                updatedLayout.Sheets.Add(ns);
            }
        }

        if (updatedLayout != null)
            session.LoadProject(newParts, newMaps, updatedLayout, AppLoc.T($"Объединены одинаковые детали: -{mergedCount} поз.", $"Merged identical parts: -{mergedCount} items"));
        else
        {
            parts.Clear(); parts.AddRange(newParts);
            layerMaps.Clear(); layerMaps.AddRange(newMaps);
            session.ClearLayout("consolidate", AppLoc.T($"Объединены одинаковые детали: -{mergedCount} поз.", $"Merged identical parts: -{mergedCount} items"));
        }
        ClearKitAppliedState();
        preview.ClearHistory();
        UpdateList();
        UpdateView();
        status.Text = AppLoc.T($"Объединено дублей: {mergedCount}. Уникальных позиций: {parts.Count}.", $"Merged duplicates: {mergedCount}. Unique items: {parts.Count}.");
    }

    private int FindIdenticalPartIndex(PartDefinition candidate, double toleranceMm)
    {
        for (int i = 0; i < parts.Count; i++)
            if (TryMatchGeometry(parts[i], candidate, toleranceMm, out _)) return i;
        return -1;
    }

    internal static bool TryMatchGeometry(PartDefinition master, PartDefinition candidate, double toleranceMm, out int matchRot)
    {
        matchRot = 0;
        if (!string.Equals(master.Material.Trim(), candidate.Material.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (Math.Abs(master.ThicknessMm - candidate.ThicknessMm) > 1e-3) return false;
        if (master.Geometry.Elements.Count != candidate.Geometry.Elements.Count) return false;

        double effTol = Math.Max(1e-4, toleranceMm);
        double boundsTol = effTol * 2.0 + 1e-4;
        double mw = master.Bounds.Width, mh = master.Bounds.Height;
        double cw = candidate.Bounds.Width, ch = candidate.Bounds.Height;
        bool sameSize = Math.Abs(mw - cw) <= boundsTol && Math.Abs(mh - ch) <= boundsTol;
        bool swappedSize = Math.Abs(mw - ch) <= boundsTol && Math.Abs(mh - cw) <= boundsTol;
        if (!sameSize && !swappedSize) return false;

        var masterSig = CanonicalElements(master, 0);
        foreach (int rot in new[] { 0, 90, 180, 270 })
        {
            if (rot is 0 or 180 && !sameSize) continue;
            if (rot is 90 or 270 && !swappedSize) continue;
            var candSig = CanonicalElements(candidate, rot);
            if (ElementsMatch(masterSig, candSig, effTol))
            {
                matchRot = rot;
                return true;
            }
        }
        return false;
    }

    private readonly record struct CanonicalElement(
        Consysto.FlatPattern.Geometry.ElementKind Kind,
        string Layer,
        double X1,
        double Y1,
        double X2,
        double Y2,
        double R,
        double MidX,
        double MidY);

    private static bool ElementsMatch(CanonicalElement[] master, CanonicalElement[] cand, double tol)
    {
        if (master.Length != cand.Length) return false;
        int n = master.Length;
        var used = new bool[n];
        int groupStart = 0;
        while (groupStart < n)
        {
            var kind = master[groupStart].Kind;
            var layer = master[groupStart].Layer;
            int groupEnd = groupStart + 1;
            while (groupEnd < n && master[groupEnd].Kind == kind && string.Equals(master[groupEnd].Layer, layer, StringComparison.Ordinal))
                groupEnd++;

            // Both arrays are sorted by (Kind, Layer, X1), so group boundaries must align exactly.
            for (int k = groupStart; k < groupEnd; k++)
            {
                if (cand[k].Kind != kind || !string.Equals(cand[k].Layer, layer, StringComparison.Ordinal))
                    return false;
            }

            int scanStart = groupStart;
            for (int i = groupStart; i < groupEnd; i++)
            {
                var m = master[i];
                while (scanStart < groupEnd && (used[scanStart] || cand[scanStart].X1 < m.X1 - tol))
                    scanStart++;

                int bestIdx = -1;
                double bestErr = double.PositiveInfinity;
                for (int j = scanStart; j < groupEnd && cand[j].X1 <= m.X1 + tol; j++)
                {
                    if (used[j]) continue;
                    double err = ElementError(in m, in cand[j]);
                    if (err <= tol && err < bestErr)
                    {
                        bestErr = err;
                        bestIdx = j;
                    }
                }
                if (bestIdx < 0) return false;
                used[bestIdx] = true;
            }

            groupStart = groupEnd;
        }
        return true;
    }

    private static double ElementError(in CanonicalElement a, in CanonicalElement b)
    {
        if (a.Kind == Consysto.FlatPattern.Geometry.ElementKind.Circle)
        {
            return Math.Max(
                Math.Max(Math.Abs(a.X1 - b.X1), Math.Abs(a.Y1 - b.Y1)),
                Math.Abs(a.R - b.R));
        }

        if (a.Kind == Consysto.FlatPattern.Geometry.ElementKind.Line)
        {
            double direct = Math.Max(
                Math.Max(Math.Abs(a.X1 - b.X1), Math.Abs(a.Y1 - b.Y1)),
                Math.Max(Math.Abs(a.X2 - b.X2), Math.Abs(a.Y2 - b.Y2)));
            double swapped = Math.Max(
                Math.Max(Math.Abs(a.X1 - b.X2), Math.Abs(a.Y1 - b.Y2)),
                Math.Max(Math.Abs(a.X2 - b.X1), Math.Abs(a.Y2 - b.Y1)));
            return Math.Min(direct, swapped);
        }

        // Arc: (X1, Y1) = normalized start or center; store center=(X1,Y1), start=(X2,Y2), mid=(MidX,MidY), R=Radius
        double centerErr = Math.Max(Math.Max(Math.Abs(a.X1 - b.X1), Math.Abs(a.Y1 - b.Y1)), Math.Abs(a.R - b.R));
        double midErr = Math.Max(Math.Abs(a.MidX - b.MidX), Math.Abs(a.MidY - b.MidY));
        // End point wasn't stored separately, wait—arc center + radius + midpoint + start vs reverse end uniquely fixes sweep sign too!
        // Even cleaner: check MidX/MidY + Start/End or store R and sweep endpoint symmetry via reflection?
        // Actually (X1,Y1)=center, (X2,Y2)=start, (MidX,MidY)=mid only needs start/end check; let's handle symmetric endpoints cleanly:
        return Math.Max(centerErr, Math.Max(midErr, Math.Max(Math.Abs(a.X2 - b.X2), Math.Abs(a.Y2 - b.Y2))));
    }

    private static CanonicalElement[] CanonicalElements(PartDefinition p, int rotDeg)
    {
        static (double X, double Y) Rot(double x, double y, int deg) => deg switch
        {
            90 => (-y, x),
            180 => (-x, -y),
            270 => (y, -x),
            _ => (x, y)
        };
        var pts = p.Geometry.Elements.SelectMany(e =>
        {
            var (x1, y1) = Rot(e.X, e.Y, rotDeg);
            if (e.Kind == Consysto.FlatPattern.Geometry.ElementKind.Line)
            {
                var (x2, y2) = Rot(e.X2, e.Y2, rotDeg);
                return new[] { (x1, y1), (x2, y2) };
            }
            if (e.Kind == Consysto.FlatPattern.Geometry.ElementKind.Circle)
                return new[] { (x1 - e.Radius, y1 - e.Radius), (x1 + e.Radius, y1 + e.Radius) };
            double s = (e.StartDegrees + rotDeg) * Math.PI / 180.0, sw = e.SweepDegrees * Math.PI / 180.0;
            return new[]
            {
                (x1 + e.Radius * Math.Cos(s), y1 + e.Radius * Math.Sin(s)),
                (x1 + e.Radius * Math.Cos(s + sw * 0.5), y1 + e.Radius * Math.Sin(s + sw * 0.5)),
                (x1 + e.Radius * Math.Cos(s + sw), y1 + e.Radius * Math.Sin(s + sw))
            };
        }).ToArray();
        double minX = pts.Length > 0 ? pts.Min(t => t.Item1) : 0;
        double minY = pts.Length > 0 ? pts.Min(t => t.Item2) : 0;

        return p.Geometry.Elements
            .Select(e =>
            {
                var (rx1, ry1) = Rot(e.X, e.Y, rotDeg);
                double x1 = rx1 - minX, y1 = ry1 - minY;
                if (e.Kind == Consysto.FlatPattern.Geometry.ElementKind.Line)
                {
                    var (rx2, ry2) = Rot(e.X2, e.Y2, rotDeg);
                    double x2 = rx2 - minX, y2 = ry2 - minY;
                    if (x2 < x1 || (x2 == x1 && y2 < y1))
                        (x1, y1, x2, y2) = (x2, y2, x1, y1);
                    return new CanonicalElement(e.Kind, e.Layer, x1, y1, x2, y2, 0, 0, 0);
                }
                if (e.Kind == Consysto.FlatPattern.Geometry.ElementKind.Arc)
                {
                    double s = (e.StartDegrees + rotDeg) * Math.PI / 180.0;
                    double sw = e.SweepDegrees * Math.PI / 180.0;
                    double sx = (rx1 + e.Radius * Math.Cos(s)) - minX;
                    double sy = (ry1 + e.Radius * Math.Sin(s)) - minY;
                    double ex = (rx1 + e.Radius * Math.Cos(s + sw)) - minX;
                    double ey = (ry1 + e.Radius * Math.Sin(s + sw)) - minY;
                    double mx = (rx1 + e.Radius * Math.Cos(s + sw * 0.5)) - minX;
                    double my = (ry1 + e.Radius * Math.Sin(s + sw * 0.5)) - minY;
                    // Canonicalize arc endpoint pair so opposite-direction CAD arcs still match
                    if (ex < sx || (ex == sx && ey < sy))
                        (sx, sy) = (ex, ey);
                    return new CanonicalElement(e.Kind, e.Layer, x1, y1, sx, sy, e.Radius, mx, my);
                }
                return new CanonicalElement(e.Kind, e.Layer, x1, y1, 0, 0, e.Radius, 0, 0);
            })
            .OrderBy(t => (int)t.Kind)
            .ThenBy(t => t.Layer, StringComparer.Ordinal)
            .ThenBy(t => t.X1)
            .ThenBy(t => t.Y1)
            .ThenBy(t => t.X2)
            .ThenBy(t => t.Y2)
            .ToArray();
    }

    void EditLayers()
    {
        int index = SelectedPartIndex;
        if (index < 0 || index >= parts.Count) { MessageBox.Show(this, AppLoc.T("Выберите деталь в списке.", "Select a part in the list.")); return; }
        try
        {
            bool useSoft = uiSettings.SoftDxfImport || parts[index].UsedSoftImport;
            var inspection = DxfLayerMapping.Inspect(parts[index].SourcePath, useSoft);
            using var dialog = new LayerMappingForm(inspection, layerMaps[index], uiSettings.ContourStitchToleranceMm, useSoft);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            var map = new Dictionary<string, LayerOperation>(dialog.Assignments, StringComparer.OrdinalIgnoreCase);
            var old = parts[index];
            var newer = BuildPartForImport(inspection, old.Quantity, map, uiSettings.ContourStitchToleranceMm, out _, useSoft);
            parts[index] = newer with { Material = old.Material, ThicknessMm = old.ThicknessMm, AllowAutoMirror = old.AllowAutoMirror };
        CarryKitBaseOnReplace(old, parts[index]);
        defaultMaterialParts.Remove(parts[index]);
            layerMaps[index] = map;
            session.ClearLayout("layer-map", AppLoc.T($"Назначены слои для «{newer.Name}»", $"Assigned layers for \"{newer.Name}\""));
            preview.ClearHistory(); UpdateList(index); UpdateView();
            status.Text = AppLoc.T($"Для «{old.Name}» назначены операции исходным слоям.", $"Assigned operations to source layers for \"{old.Name}\".");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, AppLoc.T("Слои DXF", "DXF Layers"), MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    void UpdateList(int selected = -1)
    {
        syncingGrid = true;
        try
        {
            partsGrid.Rows.Clear();
            foreach (var p in parts)
            {
                var thumb = PartPreviewRenderer.GetThumbnail(p);
                var info = $"{p.Name}\n{p.Bounds.Width:0.#} × {p.Bounds.Height:0.#} " + AppLoc.T("мм", "mm");
                partsGrid.Rows.Add(thumb, info, p.Quantity.ToString(), p.AllowAutoMirror);
            }
            if (selected >= 0 && selected < partsGrid.RowCount)
            {
                partsGrid.ClearSelection();
                partsGrid.Rows[selected].Selected = true;
            }
        }
        finally { syncingGrid = false; }
    }

    private static double Compactness(NestingResult layout) => NestingQuality.EffectiveScore(layout);

    private IrregularNestingSettings BuildOptimizeSettings(bool singleSheet)
    {
        int rotation = angleSelector.SelectedIndex switch { 1 => 45, 2 => 30, 3 => 15, 4 => 1, _ => 90 };
        var corner = uiSettings.DefaultPackingCorner;
        if (singleSheet)
        {
            return (effortSelector.SelectedIndex switch
            {
                0 => new IrregularNestingSettings(Trials: 3, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 180, TimeLimitSeconds: 15),
                2 => new IrregularNestingSettings(Trials: 12, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 420, TimeLimitSeconds: 45),
                3 => new IrregularNestingSettings(Trials: 18, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 520, TimeLimitSeconds: 90),
                4 => new IrregularNestingSettings(Trials: 24, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 600, TimeLimitSeconds: 150),
                5 => new IrregularNestingSettings(Trials: 30, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 700, TimeLimitSeconds: 240),
                _ => new IrregularNestingSettings(Trials: 6, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 300, TimeLimitSeconds: 20)
            }) with { CornerPreference = corner, MinimumRemnantDimensionMm = uiSettings.MinimumRemnantDimensionMm };
        }
        return (effortSelector.SelectedIndex switch
        {
            0 => new IrregularNestingSettings(Trials: 3, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 180, TimeLimitSeconds: 15),
            2 => new IrregularNestingSettings(Trials: 16, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 480, TimeLimitSeconds: 90),
            3 => new IrregularNestingSettings(Trials: 24, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 560, TimeLimitSeconds: 180),
            4 => new IrregularNestingSettings(Trials: 28, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 640, TimeLimitSeconds: 300),
            5 => new IrregularNestingSettings(Trials: 36, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 720, TimeLimitSeconds: 600),
            _ => new IrregularNestingSettings(Trials: 7, RotationStepDegrees: rotation, MaxCandidatesPerPlacement: 300, TimeLimitSeconds: 30)
        }) with { CornerPreference = corner, MinimumRemnantDimensionMm = uiSettings.MinimumRemnantDimensionMm };
    }

    private static string OccupiedFootprint(NestingResult layout)
    {
        return string.Join("; ", layout.Sheets.Where(s => s.Placements.Count > 0).Select(s =>
        {
            double w = s.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
            double h = s.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxY);
            return $"{w:0.#} × {h:0.#} " + AppLoc.T("мм", "mm");
        }));
    }

    private void SetOptimizationBusy(bool busy)
    {
        foreach (var control in busyControls)
        {
            if (!control.IsDisposed) control.Enabled = !busy;
        }
        foreach (var item in busyRibbonItems)
        {
            item.Enabled = !busy;
        }
        if (stopBtn != null) stopBtn.Enabled = busy;
        if (optimizeBtn != null) optimizeBtn.Enabled = !busy;
        if (optimizeSheetBtn != null) optimizeSheetBtn.Enabled = !busy;
        if (!busy) UpdateView();
    }

    private async Task OptimizeCurrentSheetAsync()
    {
        if (activeOptimization != null) return;
        if (result == null || currentSheet < 0 || currentSheet >= result.Sheets.Count)
        {
            MessageBox.Show(this, AppLoc.T("Сначала создайте раскладку или откройте лист.", "Create a layout or open a sheet first."), AppLoc.T("Оптимизация листа", "Optimize Sheet"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var targetSheet = result.Sheets[currentSheet];
        if (targetSheet.Placements.Count < 2)
        {
            status.Text = AppLoc.T("На текущем листе меньше 2 деталей — оптимизировать нечего.", "Fewer than 2 parts on the current sheet — nothing to optimize.");
            return;
        }

        var sheetOptions = new NestingOptions((double)width.Value, (double)height.Value,
            (double)gap.Value, (double)margin.Value);
        var settings = BuildOptimizeSettings(singleSheet: true);

        var groups = targetSheet.Placements.GroupBy(p => p.Part).ToList();
        var tempParts = groups.Select(g => g.Key with { Quantity = g.Count() }).ToArray();
        if (!AuditPartsBeforeNesting(tempParts)) return;
        var partMap = new Dictionary<PartDefinition, PartDefinition>(ReferenceEqualityComparer.Instance);
        var queues = new Dictionary<PartDefinition, Queue<NestingPlacement>>(ReferenceEqualityComparer.Instance);
        for (int gi = 0; gi < groups.Count; gi++)
        {
            partMap[groups[gi].Key] = tempParts[gi];
            queues[tempParts[gi]] = new Queue<NestingPlacement>(groups[gi]);
        }

        var seed = new NestingResult { Options = sheetOptions };
        var seedSheet = new NestingSheet { Index = 0 };
        foreach (var p in targetSheet.Placements)
            seedSheet.Placements.Add(p with { Part = partMap[p.Part], SheetIndex = 0 });
        seed.Sheets.Add(seedSheet);
        bool seedValid = LayoutSafety.ValidateAll(seed, out _);

        using var cancel = new CancellationTokenSource();
        activeOptimization = cancel;
        activeLiveLayout = result;
        webIsSingleSheetBusy = true;
        webProgressLimit = $"{TimeSpan.FromSeconds(settings.TimeLimitSeconds):mm\\:ss}";
        webProgressElapsed = "00:00";
        webProgressStage = AppLoc.T($"Оптимизация Листа {currentSheet + 1} ({targetSheet.Placements.Count} дет.)...", $"Optimizing Sheet {currentSheet + 1} ({targetSheet.Placements.Count} pcs)...");
        NestingResult? latestSheetWorkerPreview = null;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        SetOptimizationBusy(true);
        status.Text = webProgressStage;
        if (webActive && webReady) SendWebState();

        static NestingResult BuildUpdatedSheetLayout(
            NestingResult fullLayout,
            int sheetIdx,
            NestingResult singleSheetLayout,
            Dictionary<PartDefinition, Queue<NestingPlacement>> partQueues)
        {
            var updatedFull = new NestingResult { Options = fullLayout.Options };
            for (int si = 0; si < fullLayout.Sheets.Count; si++)
            {
                var ns = new NestingSheet { Index = si };
                if (si == sheetIdx)
                {
                    foreach (var np in singleSheetLayout.Sheets[0].Placements)
                    {
                        var orig = partQueues[np.Part].Dequeue();
                        ns.Placements.Add(orig with
                        {
                            OriginX = np.OriginX,
                            OriginY = np.OriginY,
                            RotationDegrees = np.RotationDegrees,
                            Mirrored = np.Mirrored,
                            SheetIndex = sheetIdx
                        });
                    }
                }
                else
                {
                    ns.Placements.AddRange(fullLayout.Sheets[si].Placements);
                }
                updatedFull.Sheets.Add(ns);
            }
            return updatedFull;
        }

        var progress = new Progress<IrregularNestingProgress>(p =>
        {
            if (!IsDisposed && ReferenceEquals(activeOptimization, cancel))
            {
                webProgressElapsed = $"{stopwatch.Elapsed:mm\\:ss}";
                webProgressStage = p.Message;
                status.Text = AppLoc.T($"Лист {currentSheet + 1}: {p.Message} · «Стоп» — прервать.", $"Sheet {currentSheet + 1}: {p.Message} · \"Stop\" to abort.");
                SendWebProgressTick();
            }
        });

        try
        {
            var outcome = await Task.Run(() => IrregularNestingOptimizer.Optimize(
                tempParts, sheetOptions, settings,
                p =>
                {
                    if (p.PreviewLayout != null) Volatile.Write(ref latestSheetWorkerPreview, p.PreviewLayout);
                    ((IProgress<IrregularNestingProgress>)progress).Report(p);
                },
                cancel.Token, seedValid ? seed : null), cancel.Token);
            if (IsDisposed) return;

            if (outcome.Layout.Sheets.Count != 1)
            {
                status.Text = AppLoc.T($"Не удалось уплотнить Лист {currentSheet + 1} в пределах одного листа. Раскладка сохранена.", $"Could not compact Sheet {currentSheet + 1} within a single sheet. Original layout kept.");
                return;
            }

            double oldScore = seedValid ? Compactness(seed) : double.PositiveInfinity;
            double newScore = Compactness(outcome.Layout);
            if (!seedValid || newScore + 1e-6 < oldScore)
            {
                var updatedFull = BuildUpdatedSheetLayout(result, currentSheet, outcome.Layout, queues);

                session.AdoptLayout(updatedFull, "optimize-sheet",
                    AppLoc.T($"Оптимизация Листа {currentSheet + 1}: {targetSheet.Placements.Count} дет.", $"Optimize Sheet {currentSheet + 1}: {targetSheet.Placements.Count} pcs"), true,
                    AppLoc.T($"{stopwatch.Elapsed.TotalSeconds:0.#} с", $"{stopwatch.Elapsed.TotalSeconds:0.#} s"));
                preview.ClearHistory();
                UpdateView();
                var rem = NestingQuality.Measure(outcome.Layout).LargestCleanEdgeRemnantMm2 / 1e6;
                status.Text = AppLoc.T(
                    $"Лист {currentSheet + 1} уплотнён за {stopwatch.Elapsed.TotalSeconds:0.#} с. Чистый остаток: {rem:0.###} м².",
                    $"Sheet {currentSheet + 1} compacted in {stopwatch.Elapsed.TotalSeconds:0.#} s. Clean remnant: {rem:0.###} m².");
            }
            else
            {
                status.Text = AppLoc.T(
                    $"Лист {currentSheet + 1} проверен за {stopwatch.Elapsed.TotalSeconds:0.#} с — текущая раскладка уже оптимальна.",
                    $"Sheet {currentSheet + 1} checked in {stopwatch.Elapsed.TotalSeconds:0.#} s — current layout is already optimal.");
            }
        }
        catch (OperationCanceledException)
        {
            var candidate = Volatile.Read(ref latestSheetWorkerPreview);
            if (!IsDisposed && candidate != null && candidate.Sheets.Count == 1 &&
                LayoutSafety.ValidateAll(candidate, out _) &&
                (!seedValid || Compactness(candidate) + 1e-6 < Compactness(seed)))
            {
                var updatedFull = BuildUpdatedSheetLayout(result, currentSheet, candidate, queues);
                session.AdoptLayout(updatedFull, "optimize-sheet-stop",
                    AppLoc.T($"Остановка на Листе {currentSheet + 1}: сохранён лучший найденный расклад", $"Stopped on Sheet {currentSheet + 1}: best found layout saved"), true,
                    AppLoc.T($"{stopwatch.Elapsed.TotalSeconds:0.#} с", $"{stopwatch.Elapsed.TotalSeconds:0.#} s"));
                preview.ClearHistory();
                var rem = NestingQuality.Measure(candidate).LargestCleanEdgeRemnantMm2 / 1e6;
                status.Text = AppLoc.T(
                    $"Оптимизация Листа {currentSheet + 1} остановлена за {stopwatch.Elapsed.TotalSeconds:0.#} с — сохранён лучший найденный расклад (чистый остаток {rem:0.###} м²).",
                    $"Sheet {currentSheet + 1} optimization stopped in {stopwatch.Elapsed.TotalSeconds:0.#} s — best found layout saved (clean remnant {rem:0.###} m²).");
            }
            else if (!IsDisposed)
            {
                status.Text = AppLoc.T($"Оптимизация Листа {currentSheet + 1} остановлена. Исходная раскладка сохранена.", $"Sheet {currentSheet + 1} optimization stopped. Original layout kept.");
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) MessageBox.Show(this, ex.Message, AppLoc.T("Ошибка оптимизации листа", "Sheet optimization error"),
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            activeLiveLayout = null;
            activeOptimization = null;
            if (!IsDisposed)
            {
                SetOptimizationBusy(false);
                UpdateView();
            }
        }
    }

    private Task OptimizeAsync() => RunOptimizeAsync(skipConfirm: false);

    private async Task ReplicateSelectedPairAsync()
    {
        if (activeOptimization != null) return;
        if (result == null || currentSheet < 0 || currentSheet >= result.Sheets.Count)
        {
            SendWebToast(AppLoc.T("Сначала разместите хотя бы две детали на листе.", "Place at least two parts on a sheet first."));
            return;
        }
        var sel = preview.SelectedIndices;
        if (sel.Count != 2)
        {
            SendWebToast(AppLoc.T("Выделите на листе ровно 2 детали, сложенные в нужный замок.", "Select exactly 2 parts on the sheet arranged into the desired pair."));
            return;
        }
        var sheet = result.Sheets[currentSheet];
        if (sel[0] < 0 || sel[0] >= sheet.Placements.Count || sel[1] < 0 || sel[1] >= sheet.Placements.Count)
            return;

        var pA = sheet.Placements[sel[0]];
        var pB = sheet.Placements[sel[1]];
        int pairCount = ReferenceEquals(pA.Part, pB.Part)
            ? pA.Part.Quantity / 2
            : Math.Min(pA.Part.Quantity, pB.Part.Quantity);
        if (pairCount < 1)
        {
            SendWebToast(AppLoc.T("Недостаточно деталей для тиражирования пары.", "Not enough part instances to replicate this pair."));
            return;
        }

        var sheetOptions = new NestingOptions((double)width.Value, (double)height.Value,
            (double)gap.Value, (double)margin.Value);
        var builtPair = PairCompositeBuilder.BuildFromPlacements(pA, pB, sheetOptions, pairCount, out string err);
        if (builtPair == null)
        {
            SendWebToast(err);
            return;
        }

        await RunOptimizeAsync(skipConfirm: true, customPairs: new[] { builtPair });
    }

    private bool AuditPartsBeforeNesting(IReadOnlyList<PartDefinition> list)
    {
        var failures = new List<string>();
        for (int i = 0; i < list.Count; i++)
        {
            var part = list[i];
            try
            {
                NestingPolygonGeometry.AuditForNesting(part);
            }
            catch (Exception ex)
            {
                failures.Add($"№ {i + 1} «{part.Name}»: {ex.Message}");
            }
        }
        if (failures.Count == 0) return true;
        string shown = string.Join("\n", failures.Take(12));
        if (failures.Count > 12)
            shown += AppLoc.T($"\n… и ещё {failures.Count - 12}", $"\n… and {failures.Count - 12} more");
        string body = AppLoc.T(
            $"Нестинг не запущен — обнаружены проблемы геометрии:\n\n{shown}",
            $"Nesting aborted — geometry issues found:\n\n{shown}");
        MessageBox.Show(this, body, AppLoc.T("Аудит деталей перед нестингом", "Pre-nesting part audit"),
            MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    private async Task RunOptimizeAsync(bool skipConfirm, IReadOnlyList<PairCompositeBuilder.Built>? customPairs = null)
    {
        if (activeOptimization != null) return;
        if (customPairs == null && string.Equals(uiSettings.NestMode, "fillSheets", StringComparison.OrdinalIgnoreCase))
        {
            await RunKitSheetFillAsync(skipConfirm);
            return;
        }
        if (parts.Count == 0)
        {
            string noParts = AppLoc.T("Сначала добавьте DXF-развёртки.", "Add DXF parts first.");
            if (webActive && webReady) SendWebToast(noParts);
            else MessageBox.Show(this, noParts, AppLoc.T("Нестинг", "Nesting"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!skipConfirm && result != null &&
            MessageBox.Show(this,
                AppLoc.T(
                    "Нестинг может заменить текущую ручную раскладку более компактной. Рекомендуется сначала сохранить её через «Сохранить». Продолжить?",
                    "Nesting may replace the current manual layout with a more compact one. Consider saving it first via \"Save\". Continue?"),
                AppLoc.T("Оптимизация текущей раскладки", "Optimize current layout"), MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        var sheetOptions = new NestingOptions((double)width.Value, (double)height.Value,
            (double)gap.Value, (double)margin.Value);
        if (!AuditPartsBeforeNesting(parts)) return;
        var settings = BuildOptimizeSettings(singleSheet: false);
        var current = result;
        using var cancel = new CancellationTokenSource();
        activeOptimization = cancel;
        activeLiveLayout = current;
        webIsSingleSheetBusy = false;
        NestingResult? latestWorkerPreview = null;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        SetOptimizationBusy(true);
        string latestStage = AppLoc.T(
            "Подготовка контуров. Далее: крупный скелет, вложения, GA/ALNS и ребаланс...",
            "Preparing contours. Next: large skeleton, pockets, GA/ALNS & rebalance...");
        string limitText = $"{TimeSpan.FromSeconds(settings.TimeLimitSeconds):mm\\:ss}";
        webProgressLimit = limitText;
        void RefreshStatusText()
        {
            if (IsDisposed || !ReferenceEquals(activeOptimization, cancel)) return;
            webProgressElapsed = $"{stopwatch.Elapsed:mm\\:ss}";
            webProgressStage = latestStage;
            status.Text = AppLoc.T(
                $"Нестинг [{webProgressElapsed} / {limitText}]: {latestStage} · «Стоп» — прервать.",
                $"Nesting [{webProgressElapsed} / {limitText}]: {latestStage} · \"Stop\" to abort.");
            SendWebProgressTick();
        }
        RefreshStatusText();
        if (webActive && webReady) SendWebState();
        using var liveClock = new System.Windows.Forms.Timer { Interval = 1000 };
        liveClock.Tick += (_, _) => RefreshStatusText();
        liveClock.Start();
        var lastPreviewPaint = DateTime.MinValue;
        int lastPreviewSheetCount = current?.Sheets.Count ?? -1;
        var progress = new Progress<IrregularNestingProgress>(p =>
        {
            if (IsDisposed || !ReferenceEquals(activeOptimization, cancel)) return;
            latestStage = p.Sheets > 0
                ? AppLoc.T(
                    $"{p.Message} · {p.Sheets} лист(ов), использование {p.UtilizationPercent:0.##}%",
                    $"{p.Message} · {p.Sheets} sheet(s), utilization {p.UtilizationPercent:0.##}%")
                : p.Message;
            RefreshStatusText();
            if (p.PreviewLayout != null)
            {
                activeLiveLayout = p.PreviewLayout;
                bool sheetCountChanged = p.PreviewLayout.Sheets.Count != lastPreviewSheetCount;
                if (sheetCountChanged || (DateTime.UtcNow - lastPreviewPaint).TotalMilliseconds >= 1800)
                {
                    lastPreviewPaint = DateTime.UtcNow;
                    lastPreviewSheetCount = p.PreviewLayout.Sheets.Count;
                    int totalQty = parts.Sum(pt => pt.Quantity);
                    if (sheetCountChanged && p.PreviewLayout.TotalCount < totalQty)
                        currentSheet = p.PreviewLayout.Sheets.Count - 1;
                    else
                        currentSheet = Math.Clamp(currentSheet, 0, Math.Max(0, p.PreviewLayout.Sheets.Count - 1));
                    preview.Data = p.PreviewLayout;
                    preview.Sheet = currentSheet;
                    preview.Invalidate();
                    RefreshSheetThumbnails(p.PreviewLayout);
                    if (webActive && webReady) SendWebState();
                }
            }
        });
        try
        {
            var outcome = await Task.Run(() => IrregularNestingOptimizer.OptimizeByMaterialAndThickness(
                parts.ToArray(), sheetOptions, settings, p =>
                {
                    if (p.PreviewLayout != null) Volatile.Write(ref latestWorkerPreview, p.PreviewLayout);
                    ((IProgress<IrregularNestingProgress>)progress).Report(p);
                },
                cancel.Token, customPairs != null ? null : current, customPairs,
                (mat, thk) => ResolveOptionsForGroup(mat, thk),
                (mat, thk) => ResolveSettingsForGroup(mat, thk, settings)), cancel.Token);
            if (IsDisposed) return;
            liveClock.Stop();
            bool currentSafe = current != null && current.TotalCount == parts.Sum(p => p.Quantity) &&
                LayoutSafety.ValidateAll(current, out _);
            bool better = customPairs != null
                ? LayoutSafety.ValidateAll(outcome.Layout, out _)
                : (!currentSafe || Compactness(outcome.Layout) + 1e-6 < Compactness(current!));
            if (better)
            {
                string opKind = customPairs != null ? "replicate-pair" : "optimize";
                string opDesc = customPairs != null
                    ? AppLoc.T(
                        $"Размножение пары: {outcome.Layout.Sheets.Count} лист(ов), использование {outcome.UtilizationPercent:0.##}%",
                        $"Replicate pair: {outcome.Layout.Sheets.Count} sheet(s), utilization {outcome.UtilizationPercent:0.##}%")
                    : AppLoc.T(
                        $"Геометрическая оптимизация: {outcome.Layout.Sheets.Count} лист(ов), использование {outcome.UtilizationPercent:0.##}%",
                        $"Geometric optimization: {outcome.Layout.Sheets.Count} sheet(s), utilization {outcome.UtilizationPercent:0.##}%");
                session.AdoptLayout(outcome.Layout, opKind, opDesc,
                    true,
                    AppLoc.T($"попыток {outcome.Attempts}, {stopwatch.Elapsed.TotalSeconds:0.#} с", $"{outcome.Attempts} attempts, {stopwatch.Elapsed.TotalSeconds:0.#} s"));
                currentSheet = 0;
                preview.ClearHistory();
                UpdateView();
                if (customPairs != null && webActive && webReady)
                    SendWebToast(opDesc);
            }
            else
            {
                session.RecordAttempt("optimize",
                    AppLoc.T("Оптимизация не улучшила текущую раскладку", "Optimization did not improve the current layout"), false,
                    AppLoc.T($"попыток {outcome.Attempts}, {stopwatch.Elapsed.TotalSeconds:0.#} с", $"{outcome.Attempts} attempts, {stopwatch.Elapsed.TotalSeconds:0.#} s"));
            }
            status.Text = better
                ? AppLoc.T(
                    $"Нестинг: {outcome.Layout.Sheets.Count} лист(ов), использование {outcome.UtilizationPercent:0.##}%, попыток {outcome.Attempts}, время {stopwatch.Elapsed.TotalSeconds:0.#} с. Занято: {OccupiedFootprint(outcome.Layout)}. Наибольший краевой прямоугольный остаток: {NestingQuality.Measure(outcome.Layout).LargestCleanEdgeRemnantMm2 / 1e6:0.###} м².",
                    $"Nesting: {outcome.Layout.Sheets.Count} sheet(s), utilization {outcome.UtilizationPercent:0.##}%, attempts {outcome.Attempts}, time {stopwatch.Elapsed.TotalSeconds:0.#} s. Footprint: {OccupiedFootprint(outcome.Layout)}. Largest clean edge remnant: {NestingQuality.Measure(outcome.Layout).LargestCleanEdgeRemnantMm2 / 1e6:0.###} m².")
                : AppLoc.T(
                    $"Поиск завершён за {stopwatch.Elapsed.TotalSeconds:0.#} с. Текущая раскладка не хуже найденной; она сохранена без изменений.",
                    $"Search finished in {stopwatch.Elapsed.TotalSeconds:0.#} s. Current layout is at least as good; kept unchanged.");
        }
        catch (OperationCanceledException)
        {
            liveClock.Stop();
            var candidate = Volatile.Read(ref latestWorkerPreview) ?? activeLiveLayout;
            int expectedCount = parts.Sum(p => p.Quantity);
            bool candValid = candidate != null && candidate.TotalCount == expectedCount &&
                LayoutSafety.ValidateAll(candidate, out _);
            bool currentSafe = current != null && current.TotalCount == expectedCount &&
                LayoutSafety.ValidateAll(current, out _);
            bool better = candValid && candidate != null && (!currentSafe || Compactness(candidate) + 1e-6 < Compactness(current!));
            if (!IsDisposed && better && candidate != null)
            {
                double partsArea = parts.Sum(p => NestingPolygonGeometry.Build(p, 0, false).MaterialAreaMm2 * p.Quantity);
                double util = partsArea /
                    (Math.Max(1, candidate.Sheets.Count) * sheetOptions.SheetWidthMm * sheetOptions.SheetHeightMm) * 100.0;
                session.AdoptLayout(candidate, "optimize-stop",
                    AppLoc.T($"Остановка нестинга: сохранён лучший найденный расклад ({candidate.Sheets.Count} лист(ов), {util:0.##}%)", $"Nesting stopped: best found layout saved ({candidate.Sheets.Count} sheet(s), {util:0.##}%)"),
                    true, AppLoc.T($"{stopwatch.Elapsed.TotalSeconds:0.#} с", $"{stopwatch.Elapsed.TotalSeconds:0.#} s"));
                currentSheet = Math.Clamp(currentSheet, 0, Math.Max(0, candidate.Sheets.Count - 1));
                preview.ClearHistory();
                status.Text = AppLoc.T(
                    $"Нестинг остановлен за {stopwatch.Elapsed.TotalSeconds:0.#} с — сохранён лучший найденный расклад: {candidate.Sheets.Count} лист(ов), использование {util:0.##}%, краевой остаток {NestingQuality.Measure(candidate).LargestCleanEdgeRemnantMm2 / 1e6:0.###} м².",
                    $"Nesting stopped in {stopwatch.Elapsed.TotalSeconds:0.#} s — best found layout saved: {candidate.Sheets.Count} sheet(s), utilization {util:0.##}%, edge remnant {NestingQuality.Measure(candidate).LargestCleanEdgeRemnantMm2 / 1e6:0.###} m².");
            }
            else if (!IsDisposed)
            {
                status.Text = AppLoc.T("Поиск остановлен. Текущая раскладка не хуже найденной — она сохранена.", "Search stopped. Current layout is at least as good — kept unchanged.");
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) MessageBox.Show(this, ex.Message, AppLoc.T("Ошибка нестинга", "Nesting error"),
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            liveClock.Stop();
            activeLiveLayout = null;
            activeOptimization = null;
            if (!IsDisposed)
            {
                SetOptimizationBusy(false);
                UpdateView();
            }
        }
    }

    void Calculate()
    {
        if (!AuditPartsBeforeNesting(parts)) return;
        if (string.Equals(uiSettings.NestMode, "fillSheets", StringComparison.OrdinalIgnoreCase))
        {
            RunKitSheetFillFast();
            return;
        }
        try
        {
            var layout = ShelfNesting.PlaceByMaterialAndThickness(
                parts,
                new((double)width.Value, (double)height.Value, (double)gap.Value, (double)margin.Value),
                (mat, thk) => ResolveOptionsForGroup(mat, thk));
            session.AdoptLayout(layout, "shelf", AppLoc.T($"Простая раскладка: {layout.Sheets.Count} лист(ов)", $"Simple layout: {layout.Sheets.Count} sheet(s)"));
            currentSheet = 0; preview.ClearHistory(); UpdateView();
            status.Text = AppLoc.T(
                $"{layout.TotalCount} деталей, {layout.Sheets.Count} листов. Алгоритм: размещение по габаритам, без поворота.",
                $"{layout.TotalCount} parts, {layout.Sheets.Count} sheet(s). Algorithm: bounding-box placement, no rotation.");
        }
        catch (Exception ex)
        {
            session.ClearLayout("shelf", AppLoc.T("Раскладка не удалась: ", "Layout failed: ") + ex.Message);
            preview.ClearHistory(); UpdateView();
            string err = AppLoc.T("Не удалось разместить: ", "Failed to place parts: ") + ex.Message;
            if (webActive && webReady) SendWebToast(err);
            else MessageBox.Show(this, ex.Message, AppLoc.T("Не удалось разместить", "Placement failed"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal KitFillUiSnapshot BuildKitFillUiSnapshot()
    {
        int baseTotal = lastAppliedKitCount > 0 ? parts.Sum(p => kitBaseQuantities.TryGetValue(p, out int bq) ? bq : p.Quantity) : 0;
        return new KitFillUiSnapshot(
            uiSettings.NestMode,
            uiSettings.TargetSheetCount,
            uiSettings.MaxKitCount,
            lastAppliedKitCount,
            lastRequestedMaxKits,
            baseTotal,
            kitBaseQuantities);
    }

    private void ClearKitAppliedState()
    {
        kitBaseQuantities.Clear();
        lastAppliedKitCount = 0;
        lastRequestedMaxKits = null;
    }

    private void CarryKitBaseOnReplace(PartDefinition oldPart, PartDefinition newPart)
    {
        if (kitBaseQuantities.Remove(oldPart, out int bq))
            kitBaseQuantities[newPart] = bq;
        if (defaultMaterialParts.Remove(oldPart))
            defaultMaterialParts.Add(newPart);
    }

    internal static bool IsUnspecifiedMaterial(string? material) =>
        string.IsNullOrWhiteSpace(material) ||
        material.Equals("Не указан", StringComparison.OrdinalIgnoreCase) ||
        material.Equals("Not specified", StringComparison.OrdinalIgnoreCase);

    internal void ApplyDefaultMaterialIfUnspecified(ref PartDefinition part)
    {
        if (!IsUnspecifiedMaterial(part.Material)) return;
        string defMat = (uiSettings.DefaultMaterial ?? "").Trim();
        if (string.IsNullOrEmpty(defMat)) return;
        part = part with { Material = defMat };
        defaultMaterialParts.Add(part);
    }

    internal int SetDefaultMaterial(string newMaterial)
    {
        string mat = (newMaterial ?? "").Trim();
        if (string.IsNullOrEmpty(mat)) return 0;

        string prevDefault = (uiSettings.DefaultMaterial ?? "").Trim();
        uiSettings.DefaultMaterial = mat;
        uiSettings.Save();

        var refMap = new Dictionary<PartDefinition, PartDefinition>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            if (!IsUnspecifiedMaterial(p.Material) && !defaultMaterialParts.Contains(p))
                continue;

            var updated = p with { Material = mat };
            refMap[p] = updated;
            parts[i] = updated;
            if (kitBaseQuantities.Remove(p, out int bq))
                kitBaseQuantities[updated] = bq;
            defaultMaterialParts.Remove(p);
            defaultMaterialParts.Add(updated);
        }

        if (session.Layout != null && refMap.Count > 0)
        {
            foreach (var sh in session.Layout.Sheets)
            {
                bool allUpdatedOnSheet = sh.Placements.Count > 0;
                for (int pi = 0; pi < sh.Placements.Count; pi++)
                {
                    var pl = sh.Placements[pi];
                    if (refMap.TryGetValue(pl.Part, out var nextPart))
                        sh.Placements[pi] = pl with { Part = nextPart };
                    else
                        allUpdatedOnSheet = false;
                }
                if (allUpdatedOnSheet || IsUnspecifiedMaterial(sh.Material) ||
                    (!string.IsNullOrEmpty(prevDefault) && string.Equals(sh.Material, prevDefault, StringComparison.OrdinalIgnoreCase)))
                {
                    sh.Material = mat;
                }
            }
        }

        if (refMap.Count > 0)
        {
            UpdateList();
            UpdateView();
        }
        return refMap.Count;
    }

    private (PartDefinition[] BaseParts, int[] BaseQtys) CaptureKitBaseParts()
    {
        var baseParts = new PartDefinition[parts.Count];
        var baseQtys = new int[parts.Count];
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            int q = lastAppliedKitCount > 0 && kitBaseQuantities.TryGetValue(p, out int bq)
                ? bq
                : p.Quantity;
            baseQtys[i] = Math.Max(1, q);
            baseParts[i] = p with { Quantity = baseQtys[i] };
        }
        return (baseParts, baseQtys);
    }

    private NestingResult RemapPreviewLayoutToCurrentParts(NestingResult previewLayout, IReadOnlyList<PartDefinition> previewParts)
    {
        var map = new Dictionary<PartDefinition, PartDefinition>(ReferenceEqualityComparer.Instance);
        int n = Math.Min(parts.Count, previewParts.Count);
        for (int i = 0; i < n; i++)
            map[previewParts[i]] = parts[i];

        var remapped = new NestingResult { Options = previewLayout.Options };
        foreach (var sh in previewLayout.Sheets)
        {
            var copy = new NestingSheet
            {
                Index = sh.Index,
                ThicknessMm = sh.ThicknessMm,
                Material = sh.Material
            };
            foreach (var pl in sh.Placements)
            {
                var targetPart = map.TryGetValue(pl.Part, out var mapped) ? mapped : pl.Part;
                copy.Placements.Add(pl with { Part = targetPart });
            }
            copy.Graphics.AddRange(sh.Graphics);
            remapped.Sheets.Add(copy);
        }
        return remapped;
    }

    private void AdoptKitFillResult(
        IReadOnlyList<PartDefinition> scaledParts,
        int[] baseQtys,
        NestingResult layout,
        int kitsPlaced,
        int? requestedMaxKits,
        string opKind,
        string opDesc,
        string? note)
    {
        session.AdoptPartsAndLayout(scaledParts, layout, opKind, opDesc, true, note);
        kitBaseQuantities.Clear();
        int n = Math.Min(scaledParts.Count, baseQtys.Length);
        for (int i = 0; i < n; i++)
            kitBaseQuantities[scaledParts[i]] = baseQtys[i];
        lastAppliedKitCount = kitsPlaced;
        lastRequestedMaxKits = requestedMaxKits;
        webStateBuilder.ClearAllCaches();
        thumbnailShapeCache.Clear();
        preview.ClearRenderCaches();
        currentSheet = 0;
        preview.ClearHistory();
        UpdateList();
        UpdateView();
    }

    internal void ResetPartsToKitBase()
    {
        if (lastAppliedKitCount <= 0 || parts.Count == 0) return;
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            int bq = kitBaseQuantities.TryGetValue(p, out int saved)
                ? saved
                : Math.Max(1, p.Quantity / Math.Max(1, lastAppliedKitCount));
            parts[i] = p with { Quantity = bq };
        }
        ClearKitAppliedState();
        session.ClearLayout("kit-reset", AppLoc.T("Возврат к 1 комплекту", "Restored 1 kit quantities"));
        webStateBuilder.ClearAllCaches();
        thumbnailShapeCache.Clear();
        preview.ClearRenderCaches();
        preview.ClearHistory();
        UpdateList();
        UpdateView();
        string msg = AppLoc.T("Количества деталей возвращены к 1 комплекту.", "Part quantities restored to 1 kit.");
        status.Text = msg;
        if (webActive && webReady) SendWebToast(msg);
    }

    private async Task RunKitSheetFillAsync(bool skipConfirm)
    {
        if (activeOptimization != null) return;
        if (parts.Count == 0)
        {
            string noParts = AppLoc.T("Сначала добавьте DXF-развёртки.", "Add DXF parts first.");
            if (webActive && webReady) SendWebToast(noParts);
            else MessageBox.Show(this, noParts, AppLoc.T("Нестинг", "Nesting"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!skipConfirm && result != null &&
            MessageBox.Show(this,
                AppLoc.T(
                    "Подбор комплектов заменит текущую раскладку и обновит количества деталей. Продолжить?",
                    "Kit fill will replace the current layout and update part quantities. Continue?"),
                AppLoc.T("Подбор комплектов на листы", "Fill sheets with kits"), MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        if (!AuditPartsBeforeNesting(parts)) return;
        var sheetOptions = new NestingOptions((double)width.Value, (double)height.Value,
            (double)gap.Value, (double)margin.Value);
        var settings = BuildOptimizeSettings(singleSheet: false);
        var (baseParts, baseQtys) = CaptureKitBaseParts();
        int targetSheets = Math.Clamp(uiSettings.TargetSheetCount, 1, 100);
        int? maxKits = uiSettings.MaxKitCount > 0 ? Math.Clamp(uiSettings.MaxKitCount, 1, 1000) : null;
        var request = new KitSheetFillRequest(targetSheets, maxKits);

        using var cancel = new CancellationTokenSource();
        activeOptimization = cancel;
        activeLiveLayout = result;
        activeLiveBestKits = 0;
        activeLiveBestParts = null;
        webIsSingleSheetBusy = false;
        NestingResult? latestWorkerPreview = null;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        SetOptimizationBusy(true);
        string latestStage = AppLoc.T(
            $"Подбор комплектов на {targetSheets} лист(ов)...",
            $"Fitting kits onto {targetSheets} sheet(s)...");
        string limitText = $"{TimeSpan.FromSeconds(settings.TimeLimitSeconds):mm\\:ss}";
        webProgressLimit = limitText;
        void RefreshStatusText()
        {
            if (IsDisposed || !ReferenceEquals(activeOptimization, cancel)) return;
            webProgressElapsed = $"{stopwatch.Elapsed:mm\\:ss}";
            webProgressStage = latestStage;
            status.Text = AppLoc.T(
                $"Подбор [{webProgressElapsed} / {limitText}]: {latestStage} · «Стоп» — прервать.",
                $"Kit fill [{webProgressElapsed} / {limitText}]: {latestStage} · \"Stop\" to abort.");
            SendWebProgressTick();
        }
        RefreshStatusText();
        if (webActive && webReady) SendWebState();
        using var liveClock = new System.Windows.Forms.Timer { Interval = 1000 };
        liveClock.Tick += (_, _) => RefreshStatusText();
        liveClock.Start();
        var lastPreviewPaint = DateTime.MinValue;
        int lastPreviewSheetCount = result?.Sheets.Count ?? -1;
        var progress = new Progress<KitSheetFillProgress>(p =>
        {
            if (IsDisposed || !ReferenceEquals(activeOptimization, cancel)) return;
            latestStage = p.Message;
            RefreshStatusText();
            if (p.PreviewLayout != null && p.PreviewParts != null)
            {
                var remapped = RemapPreviewLayoutToCurrentParts(p.PreviewLayout, p.PreviewParts);
                activeLiveLayout = remapped;
                bool sheetCountChanged = remapped.Sheets.Count != lastPreviewSheetCount;
                if (sheetCountChanged || (DateTime.UtcNow - lastPreviewPaint).TotalMilliseconds >= 1200)
                {
                    lastPreviewPaint = DateTime.UtcNow;
                    lastPreviewSheetCount = remapped.Sheets.Count;
                    currentSheet = Math.Clamp(currentSheet, 0, Math.Max(0, remapped.Sheets.Count - 1));
                    preview.Data = remapped;
                    preview.Sheet = currentSheet;
                    preview.Invalidate();
                    RefreshSheetThumbnails(remapped);
                    if (webActive && webReady) SendWebState();
                }
            }
        });
        try
        {
            var outcome = await Task.Run(() => KitSheetFillOptimizer.FillSheets(
                baseParts, sheetOptions, request, settings,
                p =>
                {
                    if (p.PreviewLayout != null && p.PreviewParts != null && p.BestKits >= 1)
                    {
                        activeLiveBestKits = p.BestKits;
                        activeLiveBestParts = p.PreviewParts;
                        Volatile.Write(ref latestWorkerPreview, p.PreviewLayout);
                    }
                    ((IProgress<KitSheetFillProgress>)progress).Report(p);
                },
                cancel.Token), cancel.Token);
            if (IsDisposed) return;
            liveClock.Stop();
            if (outcome.Succeeded && outcome.Layout != null)
            {
                AdoptKitFillResult(
                    outcome.ScaledParts,
                    baseQtys,
                    outcome.Layout,
                    outcome.KitsPlaced,
                    outcome.RequestedMaxKits,
                    "kit-fill",
                    outcome.SummaryMessage,
                    AppLoc.T($"попыток {outcome.TotalAttempts}, {stopwatch.Elapsed.TotalSeconds:0.#} с",
                        $"{outcome.TotalAttempts} attempts, {stopwatch.Elapsed.TotalSeconds:0.#} s"));
                status.Text = outcome.SummaryMessage;
                if (webActive && webReady) SendWebToast(outcome.SummaryMessage);
            }
            else
            {
                session.RecordAttempt("kit-fill", outcome.SummaryMessage, false,
                    AppLoc.T($"{stopwatch.Elapsed.TotalSeconds:0.#} с", $"{stopwatch.Elapsed.TotalSeconds:0.#} s"));
                status.Text = outcome.SummaryMessage;
                if (webActive && webReady) SendWebToast(outcome.SummaryMessage, "warn");
                else MessageBox.Show(this, outcome.SummaryMessage, AppLoc.T("Подбор комплектов", "Kit fill"),
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            liveClock.Stop();
            var cand = Volatile.Read(ref latestWorkerPreview);
            var candParts = activeLiveBestParts;
            int candKits = activeLiveBestKits;
            if (!IsDisposed && cand != null && candParts != null && candKits >= 1 &&
                cand.Sheets.Count <= targetSheets &&
                cand.TotalCount == candParts.Sum(x => x.Quantity) &&
                LayoutSafety.ValidateAll(cand, out _))
            {
                double matArea = baseParts.Sum(p => NestingPolygonGeometry.Build(p, 0, false).MaterialAreaMm2 * p.Quantity) * candKits;
                double util = cand.Sheets.Count > 0
                    ? matArea / (cand.Sheets.Count * sheetOptions.SheetWidthMm * sheetOptions.SheetHeightMm) * 100.0
                    : 0;
                string stopMsg = AppLoc.T(
                    $"Подбор остановлен — сохранён лучший результат: {candKits} компл. на {cand.Sheets.Count} лист(ов) ({util:0.##}%).",
                    $"Kit fill stopped — saved best result: {candKits} kit(s) on {cand.Sheets.Count} sheet(s) ({util:0.##}%).");
                AdoptKitFillResult(candParts, baseQtys, cand, candKits, maxKits, "kit-fill-stop", stopMsg,
                    AppLoc.T($"{stopwatch.Elapsed.TotalSeconds:0.#} с", $"{stopwatch.Elapsed.TotalSeconds:0.#} s"));
                status.Text = stopMsg;
                if (webActive && webReady) SendWebToast(stopMsg);
            }
            else if (!IsDisposed)
            {
                status.Text = AppLoc.T("Подбор комплектов остановлен.", "Kit fill stopped.");
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) MessageBox.Show(this, ex.Message, AppLoc.T("Ошибка подбора комплектов", "Kit fill error"),
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            liveClock.Stop();
            activeLiveLayout = null;
            activeLiveBestParts = null;
            activeLiveBestKits = 0;
            activeOptimization = null;
            if (!IsDisposed)
            {
                SetOptimizationBusy(false);
                UpdateView();
            }
        }
    }

    private void RunKitSheetFillFast()
    {
        if (parts.Count == 0)
        {
            string noParts = AppLoc.T("Сначала добавьте DXF-развёртки.", "Add DXF parts first.");
            if (webActive && webReady) SendWebToast(noParts);
            else MessageBox.Show(this, noParts, AppLoc.T("Нестинг", "Nesting"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            var sheetOptions = new NestingOptions((double)width.Value, (double)height.Value, (double)gap.Value, (double)margin.Value);
            var (baseParts, baseQtys) = CaptureKitBaseParts();
            int targetSheets = Math.Clamp(uiSettings.TargetSheetCount, 1, 100);
            int? maxKits = uiSettings.MaxKitCount > 0 ? Math.Clamp(uiSettings.MaxKitCount, 1, 1000) : null;
            var outcome = KitSheetFillOptimizer.FillSheetsFast(baseParts, sheetOptions, new KitSheetFillRequest(targetSheets, maxKits));
            if (outcome.Succeeded && outcome.Layout != null)
            {
                AdoptKitFillResult(outcome.ScaledParts, baseQtys, outcome.Layout, outcome.KitsPlaced, outcome.RequestedMaxKits,
                    "kit-fill-fast", outcome.SummaryMessage, null);
                status.Text = outcome.SummaryMessage;
                if (webActive && webReady) SendWebToast(outcome.SummaryMessage);
            }
            else
            {
                status.Text = outcome.SummaryMessage;
                if (webActive && webReady) SendWebToast(outcome.SummaryMessage, "warn");
                else MessageBox.Show(this, outcome.SummaryMessage, AppLoc.T("Быстрый подбор комплектов", "Fast kit fill"),
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            string err = AppLoc.T("Не удалось подобрать комплекты: ", "Kit fill failed: ") + ex.Message;
            if (webActive && webReady) SendWebToast(err, "warn");
            else MessageBox.Show(this, err, AppLoc.T("Не удалось разместить", "Placement failed"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void UpdateView()
    {
        updatingView = true;
        try
        {
            currentSheet = Math.Clamp(currentSheet, 0, Math.Max(0, (result?.Sheets.Count ?? 1) - 1));
            preview.Data = result;
            preview.Sheet = currentSheet;
            preview.ResetSelection();
            preview.Revalidate();
            preview.Invalidate();
            RefreshSheetThumbnails(result);
            if (exportBtn != null) exportBtn.Enabled = CanExport();
            if (exportLxdsBtn != null) exportLxdsBtn.Enabled = CanExport();
            if (webActive && webReady) SendWebState();
        }
        finally
        {
            updatingView = false;
        }
    }

    void SavePreview()
    {
        if (result == null) return;
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T("Сохранить изображение раскладки", "Save layout snapshot"),
            Filter = AppLoc.T("Изображение PNG (*.png)|*.png", "PNG image (*.png)|*.png"),
            DefaultExt = "png",
            AddExtension = true,
            FileName = $"ConsystoNest_sheet_{currentSheet + 1:000}.png"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var image = new Bitmap(Math.Max(preview.Width, 1), Math.Max(preview.Height, 1));
            preview.DrawToBitmap(image, new Rectangle(0, 0, image.Width, image.Height));
            image.Save(dlg.FileName, System.Drawing.Imaging.ImageFormat.Png);
            status.Text = AppLoc.T("Снимок раскладки сохранён: ", "Layout snapshot saved: ") + dlg.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, AppLoc.T("Ошибка сохранения PNG", "PNG save error"), MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    bool SaveProject()
    {
        if (result == null) { MessageBox.Show(this, AppLoc.T("Сначала рассчитайте раскладку.", "Calculate a layout first.")); return false; }
        using var dialog = new SaveFileDialog
        {
            Title = AppLoc.T("Сохранить раскладку Consysto", "Save Consysto layout"),
            Filter = AppLoc.T("Проект Consysto Nesting (*.cnest)|*.cnest", "Consysto Nesting project (*.cnest)|*.cnest"),
            DefaultExt = "cnest",
            AddExtension = true,
            FileName = "Consysto Nesting.cnest"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return false;
        try
        {
            NestingProjectStore.Save(dialog.FileName, parts, layerMaps, result, allowDraft: true);
            MarkProjectClean();
            status.Text = (CanExport() ? AppLoc.T("Сохранён проект: ", "Saved project: ") : AppLoc.T("Сохранён ЧЕРНОВИК с пересечениями: ", "Saved DRAFT with overlaps: ")) + dialog.FileName;
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, AppLoc.T("Не удалось сохранить проект", "Failed to save project"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    void OpenProject()
    {
        using var dialog = new OpenFileDialog
        {
            Title = AppLoc.T("Открыть раскладку (.cnest / .lxds / .nsp / .pwj5)", "Open layout (.cnest / .lxds / .nsp / .pwj5)"),
            Filter = AppLoc.T(
                "Проекты раскроя (*.cnest;*.lxds;*.nsp;*.pwj5)|*.cnest;*.lxds;*.nsp;*.pwj5|Проект Consysto (*.cnest)|*.cnest|Проект CypCut (*.lxds)|*.lxds|Проект RayTools (*.nsp)|*.nsp|Проект LaserCAD (*.pwj5)|*.pwj5",
                "Nesting projects (*.cnest;*.lxds;*.nsp;*.pwj5)|*.cnest;*.lxds;*.nsp;*.pwj5|Consysto project (*.cnest)|*.cnest|CypCut project (*.lxds)|*.lxds|RayTools project (*.nsp)|*.nsp|LaserCAD project (*.pwj5)|*.pwj5")
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            LoadProjectFile(dialog.FileName);
    }

    void OpenLxdsProject()
    {
        using var dialog = new OpenFileDialog
        {
            Title = AppLoc.T("Открыть проект CypCut (.lxds)", "Open CypCut project (.lxds)"),
            Filter = AppLoc.T(
                "Проект CypCut (*.lxds)|*.lxds|Все файлы проектов (*.lxds;*.cnest;*.nsp;*.pwj5)|*.lxds;*.cnest;*.nsp;*.pwj5",
                "CypCut project (*.lxds)|*.lxds|All project files (*.lxds;*.cnest;*.nsp;*.pwj5)|*.lxds;*.cnest;*.nsp;*.pwj5")
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            LoadProjectFile(dialog.FileName);
    }

    void OpenNspProject()
    {
        using var dialog = new OpenFileDialog
        {
            Title = AppLoc.T("Открыть проект RayTools (.nsp)", "Open RayTools project (.nsp)"),
            Filter = AppLoc.T(
                "Проект RayTools (*.nsp)|*.nsp|Все файлы проектов (*.nsp;*.cnest;*.lxds;*.pwj5)|*.nsp;*.cnest;*.lxds;*.pwj5",
                "RayTools project (*.nsp)|*.nsp|All project files (*.nsp;*.cnest;*.lxds;*.pwj5)|*.nsp;*.cnest;*.lxds;*.pwj5")
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            LoadProjectFile(dialog.FileName);
    }

    void OpenPwj5Project()
    {
        using var dialog = new OpenFileDialog
        {
            Title = AppLoc.T("Открыть проект LaserCAD (.pwj5)", "Open LaserCAD project (.pwj5)"),
            Filter = AppLoc.T(
                "Проект LaserCAD (*.pwj5)|*.pwj5|Все файлы проектов (*.pwj5;*.cnest;*.lxds;*.nsp)|*.pwj5;*.cnest;*.lxds;*.nsp",
                "LaserCAD project (*.pwj5)|*.pwj5|All project files (*.pwj5;*.cnest;*.lxds;*.nsp)|*.pwj5;*.cnest;*.lxds;*.nsp")
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            LoadProjectFile(dialog.FileName);
    }

    void LoadProjectFile(string filePath)
    {
        try
        {
            LoadedNestingProject loaded;
            string openedSummary;
            if (filePath.EndsWith(".lxds", StringComparison.OrdinalIgnoreCase))
            {
                var lxds = LxdsProjectReader.Load(filePath);
                loaded = lxds.Project;
                if (lxds.KerfContourCount > 0 || lxds.LeadInCount > 0 || lxds.MicrojointCount > 0)
                {
                    var dc = lxds.CamOptions;
                    uiSettings.CamEnableKerf = dc.EnableKerf;
                    uiSettings.CamOuterKerfMm = dc.OuterKerfMm;
                    uiSettings.CamInnerKerfMm = dc.InnerKerfMm;
                    uiSettings.CamEnableLead = dc.EnableLead;
                    uiSettings.CamLeadStyle = dc.LeadStyle;
                    uiSettings.CamLeadLengthMm = dc.LeadInLengthMm;
                    uiSettings.CamLeadArcRadiusMm = dc.LeadArcRadiusMm;
                    uiSettings.CamEnableMicrojoints = dc.EnableMicrojoints;
                    uiSettings.CamMicrojointSizeMm = dc.MicrojointSizeMm;
                    uiSettings.CamShowOverlay = true;
                    uiSettings.Save();
                }
                openedSummary = AppLoc.T(
                    $"Открыт проект CypCut: {Path.GetFileName(filePath)} (дет.: {loaded.Layout.TotalCount}, блоков: {lxds.CombinedGroupCount}, врезок: {lxds.LeadInCount}, перемычек: {lxds.MicrojointCount}).",
                    $"Opened CypCut project: {Path.GetFileName(filePath)} (parts: {loaded.Layout.TotalCount}, blocks: {lxds.CombinedGroupCount}, lead-ins: {lxds.LeadInCount}, microjoints: {lxds.MicrojointCount}).");
            }
            else if (filePath.EndsWith(".nsp", StringComparison.OrdinalIgnoreCase))
            {
                var nsp = NspProjectReader.Load(filePath);
                loaded = nsp.Project;
                if (nsp.KerfContourCount > 0 || nsp.LeadInCount > 0)
                {
                    var dc = nsp.CamOptions;
                    uiSettings.CamEnableKerf = dc.EnableKerf;
                    uiSettings.CamOuterKerfMm = dc.OuterKerfMm;
                    uiSettings.CamInnerKerfMm = dc.InnerKerfMm;
                    uiSettings.CamEnableLead = dc.EnableLead;
                    uiSettings.CamLeadStyle = dc.LeadStyle;
                    uiSettings.CamLeadLengthMm = dc.LeadInLengthMm;
                    uiSettings.CamLeadArcRadiusMm = dc.LeadArcRadiusMm;
                    uiSettings.CamShowOverlay = true;
                    uiSettings.Save();
                }
                openedSummary = AppLoc.T(
                    $"Открыт проект RayTools: {Path.GetFileName(filePath)} (поз.: {loaded.Parts.Count}, дет.: {loaded.Layout.TotalCount}, врезок: {nsp.LeadInCount}).",
                    $"Opened RayTools project: {Path.GetFileName(filePath)} (types: {loaded.Parts.Count}, parts: {loaded.Layout.TotalCount}, lead-ins: {nsp.LeadInCount}).");
            }
            else if (filePath.EndsWith(".pwj5", StringComparison.OrdinalIgnoreCase))
            {
                var pwj = Pwj5ProjectReader.Load(filePath);
                loaded = pwj.Project;
                openedSummary = AppLoc.T(
                    $"Открыт проект LaserCAD: {Path.GetFileName(filePath)} (поз.: {loaded.Parts.Count}, дет.: {loaded.Layout.TotalCount}, слоёв: {pwj.ActiveLayerCount}).",
                    $"Opened LaserCAD project: {Path.GetFileName(filePath)} (types: {loaded.Parts.Count}, parts: {loaded.Layout.TotalCount}, layers: {pwj.ActiveLayerCount}).");
            }
            else
            {
                loaded = NestingProjectStore.Load(filePath);
                openedSummary = AppLoc.T("Открыт проект: ", "Opened project: ") + filePath;
            }
            var o = loaded.Layout.Options;
            webStateBuilder.ClearAllCaches();
            thumbnailShapeCache.Clear();
            preview.ClearRenderCaches();
            double clampedW = Math.Clamp(o.SheetWidthMm, (double)width.Minimum, (double)width.Maximum);
            double clampedH = Math.Clamp(o.SheetHeightMm, (double)height.Minimum, (double)height.Maximum);
            double clampedG = Math.Clamp(o.GapMm, (double)gap.Minimum, (double)gap.Maximum);
            double clampedM = Math.Clamp(o.MarginMm, (double)margin.Minimum, (double)margin.Maximum);
            if (Math.Abs(clampedW - o.SheetWidthMm) > 1e-4 || Math.Abs(clampedH - o.SheetHeightMm) > 1e-4)
            {
                var adjusted = new NestingResult { Options = new NestingOptions(clampedW, clampedH, clampedG, clampedM) };
                adjusted.Sheets.AddRange(loaded.Layout.Sheets);
                loaded = loaded with { Layout = adjusted };
                o = adjusted.Options;
            }
            preview.ClearHistory();
            syncingSheetControls = true;
            try
            {
                width.Value = (decimal)o.SheetWidthMm; height.Value = (decimal)o.SheetHeightMm;
                gap.Value = (decimal)o.GapMm; margin.Value = (decimal)o.MarginMm;
                SyncPresetSelectionToCurrentSize();
            }
            finally { syncingSheetControls = false; }
            if (uiSettings.AutoParseFileNames && loaded.Parts.Count > 0 && loaded.Parts.All(p => p.BendCount == 0))
            {
                var updatedParts = loaded.Parts.ToList();
                var refMap = new Dictionary<PartDefinition, PartDefinition>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < updatedParts.Count; i++)
                {
                    var p = updatedParts[i];
                    string src = string.IsNullOrWhiteSpace(p.SourcePath) || p.SourcePath.StartsWith("embedded://", StringComparison.OrdinalIgnoreCase)
                        ? p.Name
                        : p.SourcePath;
                    var parsed = FileNameMetadataParser.Parse(src, uiSettings.FileNameTemplates);
                    if (parsed.BendCount is int bc && bc > 0)
                    {
                        var next = p with { BendCount = bc };
                        updatedParts[i] = next;
                        refMap[p] = next;
                    }
                }
                if (refMap.Count > 0)
                {
                    foreach (var sh in loaded.Layout.Sheets)
                    {
                        for (int k = 0; k < sh.Placements.Count; k++)
                        {
                            var pl = sh.Placements[k];
                            if (refMap.TryGetValue(pl.Part, out var nextPart))
                                sh.Placements[k] = pl with { Part = nextPart };
                        }
                    }
                    loaded = loaded with { Parts = updatedParts };
                }
            }
            session.LoadProject(loaded.Parts, loaded.LayerMaps, loaded.Layout, openedSummary);
            ClearKitAppliedState();
            stockGroupConfigs.Clear();
            SyncStockConfigsFromParts();
            if (result != null)
            {
                foreach (var sh in result.Sheets)
                {
                    if (IsUnspecifiedMaterial(sh.Material) || sh.ThicknessMm <= 0) continue;
                    var cfg = GetOrCreateStockConfig(sh.Material, sh.ThicknessMm);
                    var so = result.OptionsFor(sh);
                    cfg.WidthMm = so.SheetWidthMm;
                    cfg.HeightMm = so.SheetHeightMm;
                    cfg.GapMm = so.GapMm;
                    cfg.MarginMm = so.MarginMm;
                    var (recG, recM) = LaserGapMarginRecommendations.Recommend(sh.ThicknessMm);
                    cfg.AutoGapMargin = Math.Abs(so.GapMm - recG) <= 1e-4 && Math.Abs(so.MarginMm - recM) <= 1e-4;
                }
            }
            currentSheet = 0;
            double loadedThk = LaserGapMarginRecommendations.ResolveDominantThicknessMm(parts, result, currentSheet);
            if (loadedThk > 0)
            {
                var (recG, recM) = LaserGapMarginRecommendations.Recommend(loadedThk);
                manualGapMarginOverride = Math.Abs((double)gap.Value - recG) > 1e-4 || Math.Abs((double)margin.Value - recM) > 1e-4;
            }
            else
            {
                manualGapMarginOverride = false;
            }
            pendingFitSheet = true;
            UpdateList(); UpdateView();
            MarkProjectClean();
            status.Text = openedSummary;
            if (webActive && webReady) { SendWebToast(openedSummary); SendWebState(); }
        }
        catch (Exception ex)
        {
            string openErr = AppLoc.T("Не удалось открыть проект: ", "Failed to open project: ") + ex.Message;
            if (webActive && webReady) SendWebToast(openErr);
            else MessageBox.Show(this, ex.Message, AppLoc.T("Не удалось открыть проект", "Failed to open project"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void Export()
    {
        if (result == null) return;
        using var dlg = new FolderBrowserDialog { Description = AppLoc.T("Папка для карт раскроя DXF", "Folder for DXF nesting sheets") };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        int count = 0;
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var numbering = uiSettings.ToNumberingOptions();
            var remnantCut = uiSettings.ToRemnantCutOptions();
            foreach (var sheet in result.Sheets)
            {
                if (sheet.Placements.Count == 0 && sheet.Graphics.Count == 0) continue;
                string target = Path.Combine(dlg.SelectedPath, $"ConsystoNest_{stamp}_{sheet.Index + 1:000}.dxf");
                DxfSheetWriter.Export(result, sheet.Index, target, numbering, parts, remnantCut); count++;
            }
            NotifyExportCompleted(
                AppLoc.T(
                    $"Экспортировано {count} листов (CUT + ENGRAVE). Гибы и исключённые слои не экспортируются; контроль CAM обязателен.",
                    $"Exported {count} sheet(s) (CUT + ENGRAVE). Bends and excluded layers are omitted; CAM verification required."),
                AppLoc.T("Экспорт DXF", "DXF Export"));
        }
        catch (Exception ex) { MessageBox.Show(this, AppLoc.T($"Готовых листов: {count}. Ошибка: ", $"Exported sheets: {count}. Error: ") + ex.Message, AppLoc.T("Экспорт", "Export"), MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    void ExportNsp()
    {
        if (result == null) return;
        var nonEmpty = result.Sheets.Where(s => s.Placements.Count > 0 || s.Graphics.Count > 0).ToList();
        if (nonEmpty.Count == 0) return;
        if (nonEmpty.Count == 1)
        {
            ExportSingleSheetNsp(nonEmpty[0].Index);
            return;
        }
        using var dlg = new FolderBrowserDialog { Description = AppLoc.T("Папка для файлов RayTools (.nsp)", "Folder for RayTools (.nsp) files") };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        int count = 0;
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var numbering = uiSettings.ToNumberingOptions();
            var remnantCut = uiSettings.ToRemnantCutOptions();
            var nspOpts = new NspExportOptions(uiSettings.ToLaserCamOptions());
            foreach (var sheet in nonEmpty)
            {
                string target = Path.Combine(dlg.SelectedPath, $"ConsystoNest_{stamp}_{sheet.Index + 1:000}.nsp");
                NspSheetWriter.Export(result, sheet.Index, target, numbering, parts, nspOpts, remnantCut);
                count++;
            }
            NotifyExportCompleted(
                AppLoc.T(
                    $"Экспортировано {count} листов в RayTools (.nsp) (CUT + ENGRAVE).",
                    $"Exported {count} sheet(s) to RayTools (.nsp) (CUT + ENGRAVE)."),
                AppLoc.T("Экспорт RayTools (.nsp)", "RayTools Export (.nsp)"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, AppLoc.T($"Готовых листов: {count}. Ошибка: ", $"Exported sheets: {count}. Error: ") + ex.Message,
                AppLoc.T("Экспорт NSP", "Export NSP"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void ExportPwj5()
    {
        if (result == null) return;
        var nonEmpty = result.Sheets.Where(s => s.Placements.Count > 0 || s.Graphics.Count > 0).ToList();
        if (nonEmpty.Count == 0) return;
        if (nonEmpty.Count == 1)
        {
            ExportSingleSheetPwj5(nonEmpty[0].Index);
            return;
        }
        using var dlg = new FolderBrowserDialog { Description = AppLoc.T("Папка для файлов LaserCAD (.pwj5)", "Folder for LaserCAD (.pwj5) files") };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        int count = 0;
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var numbering = uiSettings.ToNumberingOptions();
            var remnantCut = uiSettings.ToRemnantCutOptions();
            var pwjOpts = uiSettings.ToPwj5Options();
            foreach (var sheet in nonEmpty)
            {
                string target = Path.Combine(dlg.SelectedPath, $"ConsystoNest_{stamp}_{sheet.Index + 1:000}.pwj5");
                Pwj5SheetWriter.Export(result, sheet.Index, target, numbering, parts, pwjOpts, remnantCut);
                count++;
            }
            NotifyExportCompleted(
                AppLoc.T(
                    $"Экспортировано {count} листов в LaserCAD (.pwj5) (CUT + ENGRAVE).",
                    $"Exported {count} sheet(s) to LaserCAD (.pwj5) (CUT + ENGRAVE)."),
                AppLoc.T("Экспорт LaserCAD (.pwj5)", "LaserCAD Export (.pwj5)"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, AppLoc.T($"Готовых листов: {count}. Ошибка: ", $"Exported sheets: {count}. Error: ") + ex.Message,
                AppLoc.T("Экспорт PWJ5", "Export PWJ5"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void ExportLxds()
    {
        if (result == null) return;
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T("Экспорт проекта CypCut (.lxds)", "Export CypCut project (.lxds)"),
            Filter = AppLoc.T("Проект CypCut (*.lxds)|*.lxds", "CypCut project (*.lxds)|*.lxds"),
            DefaultExt = "lxds",
            AddExtension = true,
            FileName = "ConsystoNest.lxds"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var lxdsOpts = uiSettings.ToLxdsOptions();
            LxdsSheetWriter.Export(result, dlg.FileName, uiSettings.ToNumberingOptions(), parts, lxdsOpts, uiSettings.ToRemnantCutOptions());
            NotifyExportCompleted(
                AppLoc.T(
                    $"Экспортирован проект CypCut ({result.Sheets.Count} лист., гравировка слой {lxdsOpts.EngraveChannelPort}): {dlg.FileName}",
                    $"Exported CypCut project ({result.Sheets.Count} sheet(s), engrave layer {lxdsOpts.EngraveChannelPort}): {dlg.FileName}"),
                AppLoc.T("Экспорт CypCut (.lxds)", "CypCut Export (.lxds)"));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, AppLoc.T("Экспорт LXDS", "Export LXDS"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void NotifyExportCompleted(string baseSummary, string dialogTitle)
    {
        if (!uiSettings.ShowRemnants)
        {
            string note = AppLoc.T(
                "Деловые куски в раскладку не сохранены, так как их показ отключён.",
                "Usable remnants were not saved because remnant display is disabled.");
            string full = $"{baseSummary} {note}";
            status.Text = full;
            if (webActive && webReady) SendWebToast(full, "warn");
            MessageBox.Show(this, note + "\n\n" + baseSummary,
                AppLoc.T("Экспорт без деловых кусков", "Exported without usable remnants"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!uiSettings.CutRemnants)
        {
            string full = baseSummary + " " + AppLoc.T(
                "Деловые куски не включены (вырез остатков отключён).",
                "Usable remnants omitted (remnant export is disabled).");
            status.Text = full;
            if (webActive && webReady) SendWebToast(full);
            return;
        }
        status.Text = baseSummary;
        if (webActive && webReady) SendWebToast(baseSummary);
    }

    void ExportProductionReport()
    {
        if (result == null || result.Sheets.Count == 0)
        {
            string needLayout = AppLoc.T("Сначала выполните раскладку деталей.", "Nest the parts first.");
            if (webActive && webReady) SendWebToast(needLayout);
            else MessageBox.Show(this, needLayout, AppLoc.T("Производственный отчёт", "Production Report"));
            return;
        }
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T("Производственный отчёт (.xlsx)", "Production Report (.xlsx)"), Filter = AppLoc.T("Таблица Excel (*.xlsx)|*.xlsx", "Excel workbook (*.xlsx)|*.xlsx"),
            DefaultExt = "xlsx", AddExtension = true,
            FileName = AppLoc.IsEnglish
                ? $"ConsystoNest_Production_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
                : $"ConsystoNest_Производство_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var report = ProductionAnalysis.BuildReport(parts, result, uiSettings.ToProductionSettings());
            ProductionReportExporter.ExportXlsx(dlg.FileName, report, BuildCurrentReportHeader(), BuildPartThumbnailsPng());
            status.Text = AppLoc.T($"Производственный отчёт сохранён: {dlg.FileName}", $"Production report saved: {dlg.FileName}");
            if (report.Warnings.Count > 0)
            {
                string warningText = string.Join(Environment.NewLine, report.Warnings);
                if (webActive && webReady) SendWebToast(AppLoc.T("Отчёт сохранён с предупреждениями о неполных параметрах.", "Report saved with warnings about incomplete parameters."));
                else MessageBox.Show(this, warningText, AppLoc.T("Допущения производственного расчёта", "Production calculation assumptions"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (webActive && webReady) SendWebToast(AppLoc.T("Производственный отчёт сохранён.", "Production report saved."));
        }
        catch (Exception ex)
        {
            if (webActive && webReady) SendWebToast(AppLoc.T("Ошибка производственного отчёта: ", "Production report error: ") + ex.Message);
            else MessageBox.Show(this, ex.Message, AppLoc.T("Производственный отчёт", "Production Report"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
    void ExportNumberingTable()
    {
        if (parts.Count == 0 && result == null)
        {
            string noTableParts = AppLoc.T("Нет деталей для выгрузки таблицы.", "No parts to export to table.");
            if (webActive && webReady) SendWebToast(noTableParts);
            else MessageBoxShowNumbering(noTableParts);
            return;
        }
        void MessageBoxShowNumbering(string msg) => MessageBox.Show(this, msg, AppLoc.T("Таблица нумерации", "Numbering Table"));
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T("Скачать таблицу нумерации деталей (.xlsx)", "Download part numbering table (.xlsx)"),
            Filter = AppLoc.T("Таблица Excel (*.xlsx)|*.xlsx", "Excel workbook (*.xlsx)|*.xlsx"),
            DefaultExt = "xlsx",
            AddExtension = true,
            FileName = AppLoc.IsEnglish
                ? $"ConsystoNest_Numbering_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
                : $"ConsystoNest_Нумерация_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            PartNumberingTableExporter.ExportXlsx(dlg.FileName, parts, result, uiSettings.ToNumberingOptions());
            status.Text = AppLoc.T("Таблица нумерации сохранена: ", "Numbering table saved: ") + dlg.FileName;
        }
        catch (Exception ex)
        {
            if (webActive && webReady) SendWebToast(AppLoc.T("Ошибка выгрузки таблицы: ", "Table export error: ") + ex.Message);
            else MessageBox.Show(this, ex.Message, AppLoc.T("Таблица нумерации", "Numbering Table"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static string VersionText =>
        typeof(MainForm).Assembly.GetName().Version?.ToString(3) ?? "0.1.57";

    internal bool IsIpcRunning => ipc?.IsRunning == true;
    internal string IpcPipeName => ipc?.PipeName ?? NestingProtocol.PipeName;

    internal string ResolveMcpExePath()
    {
        string baseExe = Path.Combine(AppContext.BaseDirectory, "Consysto.Nesting.Mcp.exe");
        if (File.Exists(baseExe)) return baseExe;
        string subExe = Path.Combine(AppContext.BaseDirectory, "mcp", "Consysto.Nesting.Mcp.exe");
        if (File.Exists(subExe)) return subExe;
        string installedExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Consysto Nesting", "Consysto.Nesting.Mcp.exe");
        if (File.Exists(installedExe)) return installedExe;
        return baseExe;
    }

    private async Task SyncIpcStateAsync()
    {
        if (uiSettings.McpEnabled && ipc == null)
        {
            StartIpc();
        }
        else if (!uiSettings.McpEnabled && ipc != null)
        {
            var old = ipc;
            ipc = null;
            try { await old.DisposeAsync(); } catch { }
        }
        if (!IsDisposed && !Disposing && webActive && webReady)
            SendWebState();
    }

    private void StartIpc()
    {
        if (!uiSettings.McpEnabled || ipc != null || router == null) return;
        ipc = new NestingIpcServer((operation, arguments) => router.ExecuteAsync(operation, arguments));
        if (ipc.TryStart(out var error)) return;
        ipc = null;
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "Consysto", "Nesting");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "ipc-errors.log"),
                $"{DateTimeOffset.Now:O} {error}{Environment.NewLine}");
        }
        catch { /* The application works without the local MCP bridge. */ }
    }

    private sealed class DesktopHostBridge(MainForm form) : INestingHostBridge
    {
        public string HostKind => "desktop";
        public bool AllowDirectControl => form.uiSettings.McpAllowDirectControl;
        public bool IsBusy
        {
            get
            {
                lock (form.mcpCtsGate)
                    return form.activeOptimization != null || form.activeMcpNestingCts != null;
            }
        }
        public string? LicenseError() => LicenseManager.Unlocked ? null : LicenseManager.Describe();
        public string LicenseStatus => LicenseManager.Status.ToString();

        public Task<T> RunOnHostThreadAsync<T>(Func<T> action)
        {
            if (form.IsDisposed || form.Disposing || !form.IsHandleCreated)
                return Task.FromException<T>(new NestingIpcException("Окно Consysto Nesting недоступно."));
            if (!form.InvokeRequired)
                return Task.FromResult(action());

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                form.BeginInvoke(() =>
                {
                    if (form.IsDisposed || form.Disposing)
                    {
                        tcs.TrySetException(new NestingIpcException("Окно Consysto Nesting закрыто."));
                        return;
                    }
                    try { tcs.TrySetResult(action()); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                });
            }
            catch (Exception ex)
            {
                tcs.TrySetException(new NestingIpcException("Не удалось выполнить запрос в UI: " + ex.Message));
            }
            return tcs.Task;
        }

        public NestingSessionOptions GetSessionOptions()
        {
            int rotStep = form.angleSelector.SelectedIndex switch { 1 => 45, 2 => 30, 3 => 15, 4 => 1, _ => 90 };
            return new NestingSessionOptions
            {
                SheetWidthMm = (double)form.width.Value,
                SheetHeightMm = (double)form.height.Value,
                GapMm = (double)form.gap.Value,
                MarginMm = (double)form.margin.Value,
                ReserveRightMm = form.mcpReserveRightMm,
                RotationStepDegrees = rotStep,
                MinimumRemnantDimensionMm = form.uiSettings.MinimumRemnantDimensionMm,
                MergeAllDxfLayersToCut = form.uiSettings.MergeAllDxfLayersToCut,
                SoftDxfImport = form.uiSettings.SoftDxfImport,
                MergeIdenticalPartsOnImport = form.uiSettings.MergeIdenticalPartsOnImport,
                AutoParseFileNames = form.uiSettings.AutoParseFileNames,
                ContourStitchToleranceMm = form.uiSettings.ContourStitchToleranceMm,
                FileNameTemplates = form.uiSettings.FileNameTemplates.ToList(),
                CurrentProjectPath = form.mcpProjectPath
            };
        }

        public void ApplySessionOptions(NestingSessionOptions updated)
        {
            form.syncingSheetControls = true;
            try
            {
                form.width.Value = (decimal)Math.Clamp(updated.SheetWidthMm, (double)form.width.Minimum, (double)form.width.Maximum);
                form.height.Value = (decimal)Math.Clamp(updated.SheetHeightMm, (double)form.height.Minimum, (double)form.height.Maximum);
                form.gap.Value = (decimal)Math.Clamp(updated.GapMm, (double)form.gap.Minimum, (double)form.gap.Maximum);
                form.margin.Value = (decimal)Math.Clamp(updated.MarginMm, (double)form.margin.Minimum, (double)form.margin.Maximum);
                form.angleSelector.SelectedIndex = updated.RotationStepDegrees switch { 45 => 1, 30 => 2, 15 => 3, 1 => 4, _ => 0 };
                form.SyncPresetSelectionToCurrentSize();
                form.mcpReserveRightMm = updated.ReserveRightMm;
                form.uiSettings.MinimumRemnantDimensionMm = updated.MinimumRemnantDimensionMm;
                form.mcpProjectPath = updated.CurrentProjectPath;
            }
            finally
            {
                form.syncingSheetControls = false;
            }
        }

        public ProductionSettings GetProductionSettings() => form.uiSettings.ToProductionSettings();
        public CostCalculatorSettings GetCostCalculatorSettings() => form.uiSettings.ToCostCalculatorSettings();
        public LxdsExportOptions GetLxdsExportOptions() => form.uiSettings.ToLxdsOptions();
        public PartNumberingOptions GetPartNumberingOptions() => form.uiSettings.ToNumberingOptions();

        public byte[]? RenderSheetPng(NestingResult layout, int sheetIndex, IReadOnlyList<PartDefinition> parts,
            SheetRenderOptions options, out int widthPx, out int heightPx)
        {
            var res = SheetPngRenderer.RenderPng(layout, sheetIndex, parts, options);
            widthPx = res.WidthPx;
            heightPx = res.HeightPx;
            return res.PngBytes;
        }

        public void OnSessionMutated(string operation)
        {
            if (operation is NestingOperations.OpenProject or NestingOperations.ImportParts or NestingOperations.RunNesting)
            {
                form.pendingFitSheet = true;
                form.currentSheet = 0;
            }
            form.UpdateList();
            form.UpdateView();
            if (form.webActive && form.webReady) form.SendWebState();
        }

        public async Task<InventorIptExport?> TryExportInventorIptAsync(string iptPath, CancellationToken cancellationToken)
        {
            var res = await InventorImportService.ExportFlatPatternAsync(iptPath, cancellationToken).ConfigureAwait(false);
            return new InventorIptExport(res.DxfPath, res.Material, res.ThicknessMm);
        }

        public int AppliedKitCount => form.lastAppliedKitCount;

        public IReadOnlyDictionary<PartDefinition, int> GetKitBaseQuantities() =>
            new Dictionary<PartDefinition, int>(form.kitBaseQuantities, ReferenceEqualityComparer.Instance);

        public void RecordKitFill(IReadOnlyDictionary<PartDefinition, int> baseQuantities, int kitsApplied, int? maxKits)
        {
            form.kitBaseQuantities.Clear();
            foreach (var kv in baseQuantities)
                form.kitBaseQuantities[kv.Key] = kv.Value;
            form.lastAppliedKitCount = kitsApplied;
            form.lastRequestedMaxKits = maxKits;
        }

        public bool ResetKitQuantities()
        {
            if (form.lastAppliedKitCount <= 0 || form.parts.Count == 0) return false;
            form.ResetPartsToKitBase();
            return true;
        }

        public CancellationToken BeginNestingOperation()
        {
            lock (form.mcpCtsGate)
            {
                if (form.activeOptimization != null || form.activeMcpNestingCts != null)
                    throw new NestingIpcException("Уже выполняется расчёт раскладки.");
                form.activeMcpNestingCts = new CancellationTokenSource();
                return form.activeMcpNestingCts.Token;
            }
        }

        public void EndNestingOperation()
        {
            lock (form.mcpCtsGate)
            {
                form.activeMcpNestingCts?.Dispose();
                form.activeMcpNestingCts = null;
            }
        }

        public bool CancelNestingOperation()
        {
            bool cancelled = false;
            lock (form.mcpCtsGate)
            {
                if (form.activeMcpNestingCts != null)
                {
                    try { form.activeMcpNestingCts.Cancel(); } catch { }
                    cancelled = true;
                }
            }
            if (form.activeOptimization != null)
            {
                try { form.activeOptimization.Cancel(); cancelled = true; } catch { }
            }
            return cancelled;
        }
    }

    private void ShowProposalState()
    {
        var pending = workspace.Pending;
        if (proposalBar == null || proposalLabel == null || proposalRow == null) return;
        if (pending == null)
        {
            showingProposalPreview = false;
            lastProposalId = Guid.Empty;
            proposalBar.Visible = false;
            proposalRow.Height = 0;
            preview.ReviewMode = false;
            if (result != null)
            {
                currentSheet = Math.Clamp(currentSheet, 0, Math.Max(0, result.Sheets.Count - 1));
                preview.Data = result;
                preview.Sheet = currentSheet;
                preview.Invalidate();
            }
            if (webActive && webReady) SendWebState();
            return;
        }
        if (pending.Id != lastProposalId)
        {
            lastProposalId = pending.Id;
            showingProposalPreview = true;
            pendingFitSheet = true;
        }
        var shownLayout = ResolveShownLayout();
        if (shownLayout != null)
        {
            currentSheet = Math.Clamp(currentSheet, 0, Math.Max(0, shownLayout.Sheets.Count - 1));
            preview.Data = shownLayout;
            preview.Sheet = currentSheet;
            preview.Invalidate();
        }
        var shown = LayoutSnapshot.Proposal(pending);
        var current = LayoutSnapshot.Evaluate(session)?.UtilizationPercent ?? 0;
        string notePart = string.IsNullOrWhiteSpace(pending.Note) ? "" : $" [{pending.Note.Trim()}]";
        proposalLabel.Text = AppLoc.T(
            $"Предложение ИИ{notePart}: листов {pending.Layout.Sheets.Count}, деталей {pending.Layout.TotalCount}" +
            (shown.Evaluation == null ? "" : $", использование {shown.Evaluation.UtilizationPercent:0.##}% (сейчас {current:0.##}%)") +
            " — применить? Текущая раскладка защищена до вашего решения.",
            $"AI proposal{notePart}: {pending.Layout.Sheets.Count} sheet(s), {pending.Layout.TotalCount} part(s)" +
            (shown.Evaluation == null ? "" : $", utilization {shown.Evaluation.UtilizationPercent:0.##}% (currently {current:0.##}%)") +
            " — apply? Your current layout is preserved until you decide.");
        proposalBar.Visible = true;
        proposalRow.Height = 40;
        preview.ReviewMode = true;
        status.Text = AppLoc.T("ИИ предложил вариант раскладки. Применить или отклонить.", "AI proposed a layout option. Apply or reject.");
        if (webActive && webReady) SendWebState();
    }

    private void ToggleProposalPreview()
    {
        if (workspace.Pending == null) return;
        showingProposalPreview = !showingProposalPreview;
        var shownLayout = ResolveShownLayout();
        if (shownLayout != null)
        {
            currentSheet = Math.Clamp(currentSheet, 0, Math.Max(0, shownLayout.Sheets.Count - 1));
            preview.Data = shownLayout;
            preview.Sheet = currentSheet;
            preview.Invalidate();
        }
        pendingFitSheet = true;
        if (webActive && webReady) SendWebState();
    }

    private void ApplyProposal()
    {
        var outcome = workspace.ApplyPending();
        status.Text = outcome.Ok ? outcome.Reason : AppLoc.T("Не применено: ", "Not applied: ") + outcome.Reason;
        if (outcome.Ok)
        {
            preview.ClearHistory();
            currentSheet = 0;
            UpdateView();
        }
    }
}
