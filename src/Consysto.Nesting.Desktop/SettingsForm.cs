using Consysto.Nesting.Core;

namespace Consysto.Nesting.Desktop;

internal sealed class SettingsForm : Form
{
    private readonly UiSettings settings;
    private readonly DataGridView presetsGrid = new();
    private readonly NumericUpDown newW = new() { Minimum = 100, Maximum = 10000, Value = 3000, Width = 85 };
    private readonly NumericUpDown newH = new() { Minimum = 100, Maximum = 10000, Value = 1500, Width = 85 };
    private readonly TextBox newName = new() { Width = 150, PlaceholderText = AppLoc.T("Напр. 1500 × 3000", "e.g. 1500 × 3000") };

    private readonly ComboBox languageSelector = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = 220
    };
    private readonly CheckBox mergeCheck = new()
    {
        Text = AppLoc.T("Объединять одинаковые детали при добавлении в список (увеличивать количество)", "Merge identical parts on import (increment quantity)"),
        AutoSize = true
    };
    private readonly CheckBox mergeLayersCheck = new()
    {
        Text = AppLoc.T("Слить все слои DXF в один слой резки (CUT, как в CypCut)", "Merge all DXF layers into a single cutting layer (CUT, CypCut mode)"),
        AutoSize = true
    };
    private readonly CheckBox softDxfCheck = new()
    {
        Text = AppLoc.T("Мягкий импорт DXF (авто-единицы, пропуск аннотаций, очистка контуров)", "Soft DXF import (auto units, skip annotations, clean contours)"),
        AutoSize = true
    };
    private readonly CheckBox colorCheck = new()
    {
        Text = AppLoc.T("Окрашивать каждую уникальную деталь на листе в индивидуальный цвет", "Color each unique part on sheet individually"),
        AutoSize = true
    };
    private readonly NumericUpDown stitchTolerance = new()
    {
        DecimalPlaces = 3,
        Increment = 0.01m,
        Minimum = 0.000m,
        Maximum = 0.500m,
        Value = 0.050m,
        Width = 90
    };
    private readonly NumericUpDown duplicateTolerance = new()
    {
        DecimalPlaces = 3,
        Increment = 0.01m,
        Minimum = 0.000m,
        Maximum = 2.000m,
        Value = 0.050m,
        Width = 90
    };
    private readonly ComboBox cornerSelector = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = 285
    };

    private readonly NumericUpDown cutSpeed = new() { Minimum = 1, Maximum = 1000000, DecimalPlaces = 0, Width = 100 };
    private readonly NumericUpDown engraveSpeed = new() { Minimum = 1, Maximum = 1000000, DecimalPlaces = 0, Width = 100 };
    private readonly NumericUpDown pierceSeconds = new() { Minimum = 0, Maximum = 3600, DecimalPlaces = 2, Increment = 0.1m, Width = 100 };
    private readonly NumericUpDown kerfAllowance = new() { Minimum = 0, Maximum = 20, DecimalPlaces = 2, Increment = 0.1m, Width = 100 };
    private readonly NumericUpDown minRemnant = new() { Minimum = 0, Maximum = 10000, DecimalPlaces = 0, Width = 100 };
    private readonly DataGridView densityGrid = new();
    public SettingsForm(UiSettings settings)
    {
        this.settings = settings;
        Text = AppLoc.T("Настройки — Consysto Nesting", "Settings — Consysto Nesting");
        Size = new Size(640, 520);
        MinimumSize = new Size(560, 460);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Color.FromArgb(245, 248, 250);

        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(10, 6) };
        tabs.TabPages.Add(BuildPresetsTab());
        tabs.TabPages.Add(BuildGeneralTab());
        tabs.TabPages.Add(BuildProductionTab());
        tabs.TabPages.Add(BuildCadTab());

        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 46,
            Padding = new Padding(8, 6, 10, 6)
        };
        var okBtn = new Button
        {
            Text = AppLoc.T("Сохранить и закрыть", "Save & Close"),
            AutoSize = true,
            Height = 32,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(25, 117, 94),
            ForeColor = Color.White
        };
        okBtn.Click += (_, _) =>
        {
            SavePresetsFromGrid();
            settings.Language = languageSelector.SelectedIndex switch
            {
                1 => "ru",
                2 => "en",
                _ => "auto"
            };
            AppLoc.Apply(settings.Language);
            settings.MergeIdenticalPartsOnImport = mergeCheck.Checked;
            settings.MergeAllDxfLayersToCut = mergeLayersCheck.Checked;
            settings.SoftDxfImport = softDxfCheck.Checked;
            settings.ColorByPart = colorCheck.Checked;
            settings.ContourStitchToleranceMm = (double)stitchTolerance.Value;
            settings.DuplicateGeometryToleranceMm = (double)duplicateTolerance.Value;
            settings.DefaultPackingCorner = cornerSelector.SelectedIndex switch
            {
                1 => PackingCornerPreference.TopLeft,
                2 => PackingCornerPreference.BottomLeft,
                3 => PackingCornerPreference.TopRight,
                4 => PackingCornerPreference.BottomRight,
                _ => PackingCornerPreference.Auto
            };
            SaveProductionSettings();
            settings.Save();
            DialogResult = DialogResult.OK;
            Close();
        };
        var cancelBtn = new Button { Text = AppLoc.T("Отмена", "Cancel"), AutoSize = true, Height = 32 };
        cancelBtn.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        bottom.Controls.Add(okBtn);
        bottom.Controls.Add(cancelBtn);

        Controls.Add(tabs);
        Controls.Add(bottom);
    }

    private TabPage BuildPresetsTab()
    {
        var page = new TabPage(AppLoc.T("Форматы листов", "Sheet Presets")) { Padding = new Padding(10), BackColor = Color.White };
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        presetsGrid.Dock = DockStyle.Fill;
        presetsGrid.AllowUserToAddRows = false;
        presetsGrid.AllowUserToDeleteRows = false;
        presetsGrid.RowHeadersVisible = false;
        presetsGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        presetsGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        presetsGrid.BackgroundColor = Color.White;
        presetsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = AppLoc.T("Название", "Name"), FillWeight = 45 });
        presetsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = AppLoc.T("Лист X, мм", "Sheet X, mm"), FillWeight = 25 });
        presetsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = AppLoc.T("Лист Y, мм", "Sheet Y, mm"), FillWeight = 25 });
        RefreshGrid();
        root.Controls.Add(presetsGrid, 0, 0);

        var addBar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(0, 6, 0, 0) };
        addBar.Controls.Add(new Label { Text = AppLoc.T("Имя:", "Name:"), AutoSize = true, Margin = new Padding(0, 5, 4, 0) });
        addBar.Controls.Add(newName);
        addBar.Controls.Add(new Label { Text = "X:", AutoSize = true, Margin = new Padding(8, 5, 4, 0) });
        addBar.Controls.Add(newW);
        addBar.Controls.Add(new Label { Text = "Y:", AutoSize = true, Margin = new Padding(8, 5, 4, 0) });
        addBar.Controls.Add(newH);
        var addBtn = new Button { Text = AppLoc.T("+ Добавить", "+ Add"), AutoSize = true, Height = 28 };
        addBtn.Click += (_, _) =>
        {
            double w = (double)newW.Value, h = (double)newH.Value;
            string name = string.IsNullOrWhiteSpace(newName.Text) ? AppLoc.T($"{h:0} × {w:0} мм", $"{h:0} × {w:0} mm") : newName.Text.Trim();
            presetsGrid.Rows.Add(name, w.ToString("0"), h.ToString("0"));
            newName.Clear();
        };
        addBar.Controls.Add(addBtn);
        root.Controls.Add(addBar, 0, 1);

        var actionsBar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var delBtn = new Button { Text = AppLoc.T("Удалить выбранный", "Remove Selected"), AutoSize = true, Height = 28 };
        delBtn.Click += (_, _) =>
        {
            if (presetsGrid.SelectedRows.Count > 0 && presetsGrid.Rows.Count > 1)
                presetsGrid.Rows.RemoveAt(presetsGrid.SelectedRows[0].Index);
        };
        var resetBtn = new Button { Text = AppLoc.T("Сбросить по умолчанию", "Reset to Defaults"), AutoSize = true, Height = 28 };
        resetBtn.Click += (_, _) =>
        {
            settings.SheetPresets = UiSettings.DefaultPresets(AppLoc.IsEnglish);
            RefreshGrid();
        };
        actionsBar.Controls.Add(delBtn);
        actionsBar.Controls.Add(resetBtn);
        root.Controls.Add(actionsBar, 0, 2);

        page.Controls.Add(root);
        return page;
    }

    private void RefreshGrid()
    {
        presetsGrid.Rows.Clear();
        foreach (var p in settings.SheetPresets)
            presetsGrid.Rows.Add(p.Name, p.WidthMm.ToString("0"), p.HeightMm.ToString("0"));
    }

    private void SavePresetsFromGrid()
    {
        var list = new List<SheetPreset>();
        foreach (DataGridViewRow row in presetsGrid.Rows)
        {
            var name = row.Cells[0].Value?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!double.TryParse(row.Cells[1].Value?.ToString(), out double w) || w < 100 || w > 10000) continue;
            if (!double.TryParse(row.Cells[2].Value?.ToString(), out double h) || h < 100 || h > 10000) continue;
            list.Add(new SheetPreset(name, w, h));
        }
        if (list.Count > 0)
            settings.SheetPresets = list;
    }

    private TabPage BuildGeneralTab()
    {
        var page = new TabPage(AppLoc.T("Импорт и вид", "Import & View")) { Padding = new Padding(14), BackColor = Color.White };
        mergeCheck.Checked = settings.MergeIdenticalPartsOnImport;
        mergeLayersCheck.Checked = settings.MergeAllDxfLayersToCut;
        softDxfCheck.Checked = settings.SoftDxfImport;
        colorCheck.Checked = settings.ColorByPart;
        stitchTolerance.Value = (decimal)Math.Clamp(settings.ContourStitchToleranceMm, 0.0, 0.5);
        duplicateTolerance.Value = (decimal)Math.Clamp(settings.DuplicateGeometryToleranceMm, 0.0, 2.0);
        languageSelector.Items.Clear();
        languageSelector.Items.AddRange(new object[]
        {
            AppLoc.T("Авто (язык Windows)", "Auto (Windows)"),
            "Русский",
            "English"
        });
        languageSelector.SelectedIndex = settings.Language switch
        {
            "ru" => 1,
            "en" => 2,
            _ => 0
        };
        cornerSelector.Items.Clear();
        cornerSelector.Items.AddRange(new object[]
        {
            AppLoc.T("Авто (максимальный деловой остаток)", "Auto (maximize usable remnant)"),
            AppLoc.T("К левому верхнему углу (← ↑)", "Top-Left Corner (← ↑)"),
            AppLoc.T("К левому нижнему углу (← ↓)", "Bottom-Left Corner (← ↓)"),
            AppLoc.T("К правому верхнему углу (→ ↑)", "Top-Right Corner (→ ↑)"),
            AppLoc.T("К правому нижнему углу (→ ↓)", "Bottom-Right Corner (→ ↓)")
        });
        cornerSelector.SelectedIndex = settings.DefaultPackingCorner switch
        {
            PackingCornerPreference.TopLeft => 1,
            PackingCornerPreference.BottomLeft => 2,
            PackingCornerPreference.TopRight => 3,
            PackingCornerPreference.BottomRight => 4,
            _ => 0
        };

        var stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        var langRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 10) };
        langRow.Controls.Add(new Label
        {
            Text = AppLoc.T("Язык интерфейса:", "Interface language:"),
            AutoSize = true,
            Margin = new Padding(0, 5, 8, 0)
        });
        langRow.Controls.Add(languageSelector);
        stack.Controls.Add(langRow);
        mergeCheck.Margin = new Padding(0, 4, 0, 12);
        mergeLayersCheck.Margin = new Padding(0, 4, 0, 10);
        softDxfCheck.Margin = new Padding(0, 4, 0, 10);
        colorCheck.Margin = new Padding(0, 4, 0, 16);
        stack.Controls.Add(mergeLayersCheck);
        stack.Controls.Add(softDxfCheck);
        stack.Controls.Add(mergeCheck);
        stack.Controls.Add(colorCheck);

        var stitchRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 4, 0, 4) };
        stitchRow.Controls.Add(new Label
        {
            Text = AppLoc.T("Порог автосшивки микроразрывов контура DXF, мм:", "DXF micro-gap auto-stitch threshold, mm:"),
            AutoSize = true,
            Margin = new Padding(0, 5, 8, 0)
        });
        stitchRow.Controls.Add(stitchTolerance);
        stack.Controls.Add(stitchRow);
        stack.Controls.Add(new Label
        {
            Text = AppLoc.T("Микроразрывы CAD меньше указанного порога (по умолчанию 0,05 мм) замыкаются автоматически при импорте DXF.", "CAD micro-gaps smaller than this threshold (default 0.05 mm) are closed automatically on DXF import."),
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            ForeColor = Color.FromArgb(95, 108, 120),
            Margin = new Padding(0, 0, 0, 12)
        });

        var dupRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 4, 0, 4) };
        dupRow.Controls.Add(new Label
        {
            Text = AppLoc.T("Допуск отличия геометрии при объединении деталей, мм:", "Geometry tolerance when merging identical parts, mm:"),
            AutoSize = true,
            Margin = new Padding(0, 5, 8, 0)
        });
        dupRow.Controls.Add(duplicateTolerance);
        stack.Controls.Add(dupRow);
        stack.Controls.Add(new Label
        {
            Text = AppLoc.T("Детали с расхождением габаритов и элементов контура больше этого допуска (по умолчанию 0,05 мм) считаются разными позициями.", "Parts whose dimensions or contour elements differ by more than this tolerance (default 0.05 mm) are treated as distinct items."),
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            ForeColor = Color.FromArgb(95, 108, 120),
            Margin = new Padding(0, 0, 0, 12)
        });

        var cornerRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 4, 0, 4) };
        cornerRow.Controls.Add(new Label
        {
            Text = AppLoc.T("Прижим деталей по умолчанию:", "Default packing corner:"),
            AutoSize = true,
            Margin = new Padding(0, 5, 8, 0)
        });
        cornerRow.Controls.Add(cornerSelector);
        stack.Controls.Add(cornerRow);
        stack.Controls.Add(new Label
        {
            Text = AppLoc.T("Определяет угол, к которому финишный проход в первую очередь прижимает детали при равноценных деловых остатках (или «Авто» — выбор лучшего края).", "Defines which corner the finishing pass compacts parts toward when remnants are equivalent (or Auto to pick the best edge)."),
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            ForeColor = Color.FromArgb(95, 108, 120),
            Margin = new Padding(0, 0, 0, 8)
        });

        page.Controls.Add(stack);
        return page;
    }

    private TabPage BuildProductionTab()
    {
        var page = new TabPage(AppLoc.T("Производство", "Production")) { Padding = new Padding(12), BackColor = Color.White };
        cutSpeed.Value = (decimal)Math.Clamp(settings.CutSpeedMmPerMin, 1, 1000000);
        engraveSpeed.Value = (decimal)Math.Clamp(settings.EngraveSpeedMmPerMin, 1, 1000000);
        pierceSeconds.Value = (decimal)Math.Clamp(settings.PierceSeconds, 0, 3600);
        kerfAllowance.Value = (decimal)Math.Clamp(settings.KerfAllowanceMm, 0, 20);
        minRemnant.Value = (decimal)Math.Clamp(settings.MinimumRemnantDimensionMm, 0, 10000);
        densityGrid.Dock = DockStyle.Fill;
        densityGrid.AllowUserToAddRows = true; densityGrid.AllowUserToDeleteRows = true;
        densityGrid.RowHeadersVisible = false; densityGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        densityGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = AppLoc.T("Материал", "Material") });
        densityGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = AppLoc.T("Плотность, кг/м³", "Density, kg/m³") });
        foreach (var item in settings.MaterialDensitiesKgM3.OrderBy(x => x.Key)) densityGrid.Rows.Add(item.Key, item.Value.ToString("0.##"));
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 150)); root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 3 };
        fields.Controls.Add(new Label { Text = AppLoc.T("Скорость резки, мм/мин", "Cutting speed, mm/min"), AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0); fields.Controls.Add(cutSpeed, 1, 0);
        fields.Controls.Add(new Label { Text = AppLoc.T("Скорость гравировки, мм/мин", "Engraving speed, mm/min"), AutoSize = true, Anchor = AnchorStyles.Left }, 2, 0); fields.Controls.Add(engraveSpeed, 3, 0);
        fields.Controls.Add(new Label { Text = AppLoc.T("Время прокола, сек", "Pierce time, s"), AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1); fields.Controls.Add(pierceSeconds, 1, 1);
        fields.Controls.Add(new Label { Text = AppLoc.T("Припуск реза, мм", "Kerf allowance, mm"), AutoSize = true, Anchor = AnchorStyles.Left }, 2, 1); fields.Controls.Add(kerfAllowance, 3, 1);
        fields.Controls.Add(new Label { Text = AppLoc.T("Мин. размер остатка, мм", "Min remnant side, mm"), AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2); fields.Controls.Add(minRemnant, 1, 2);
        root.Controls.Add(fields, 0, 0); root.Controls.Add(densityGrid, 0, 1);
        root.Controls.Add(new Label { Text = AppLoc.T("Плотности используются для оценки массы. Скорости и время прокола — ориентировочные параметры станка; итоговое время не заменяет CAM-симуляцию.", "Densities are used for mass estimation. Speeds and pierce time are machine estimates and do not replace CAM simulation."), AutoSize = true, MaximumSize = new Size(570, 0), ForeColor = Color.FromArgb(95, 108, 120), Dock = DockStyle.Fill }, 0, 2);
        page.Controls.Add(root); return page;
    }

    private void SaveProductionSettings()
    {
        densityGrid.EndEdit();
        settings.CutSpeedMmPerMin = (double)cutSpeed.Value; settings.EngraveSpeedMmPerMin = (double)engraveSpeed.Value;
        settings.PierceSeconds = (double)pierceSeconds.Value; settings.KerfAllowanceMm = (double)kerfAllowance.Value;
        settings.MinimumRemnantDimensionMm = (double)minRemnant.Value;
        var densities = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow row in densityGrid.Rows)
        {
            string? name = row.Cells[0].Value?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!double.TryParse(row.Cells[1].Value?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out double value) &&
                !double.TryParse(row.Cells[1].Value?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) continue;
            if (value > 0 && value <= 100000) densities[name] = value;
        }
        settings.MaterialDensitiesKgM3 = densities;
    }
    private static TabPage BuildCadTab()
    {
        var page = new TabPage(AppLoc.T("Обнаруженные CAD", "Detected CAD")) { Padding = new Padding(10), BackColor = Color.White };
        var box = new ListBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 9.5f) };
        foreach (var c in CadDiscovery.Scan())
        {
            box.Items.Add($"{c.Vendor}: {c.Status}");
            foreach (var prod in c.InstalledProducts)
                box.Items.Add("    • " + prod);
        }
        page.Controls.Add(new Label
        {
            Text = AppLoc.T("Сведения об установленных CAD-системах (чтение без запуска):", "Installed CAD systems detected (read-only, never launched):"),
            Dock = DockStyle.Top,
            Height = 26,
            Font = new Font("Segoe UI Semibold", 9.5f)
        });
        page.Controls.Add(box);
        box.BringToFront();
        return page;
    }
}



