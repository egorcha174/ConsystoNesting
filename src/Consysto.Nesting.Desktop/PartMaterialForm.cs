namespace Consysto.Nesting.Desktop;

internal sealed class PartMaterialForm : Form
{
    private readonly TextBox material = new() { Width = 250 };
    private readonly NumericUpDown thickness = new() { Minimum = 0, Maximum = 300, DecimalPlaces = 3, Increment = 0.1m, Width = 120 };
    public string Material => material.Text.Trim();
    public double ThicknessMm => (double)thickness.Value;
    public PartMaterialForm(string name, string currentMaterial, double currentThickness)
    {
        Text = AppLoc.T("Материал и толщина — ", "Material & Thickness — ") + name; Width = 430; Height = 190;
        StartPosition = FormStartPosition.CenterParent; FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 2, RowCount = 3 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140)); root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.Controls.Add(new Label { Text = AppLoc.T("Материал", "Material"), AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        material.Text = currentMaterial; root.Controls.Add(material, 1, 0);
        root.Controls.Add(new Label { Text = AppLoc.T("Толщина, мм", "Thickness, mm"), AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        thickness.Value = (decimal)Math.Clamp(currentThickness, 0, 300); root.Controls.Add(thickness, 1, 1);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var ok = new Button { Text = AppLoc.T("Применить", "Apply"), DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = AppLoc.T("Отмена", "Cancel"), DialogResult = DialogResult.Cancel, AutoSize = true };
        buttons.Controls.Add(ok); buttons.Controls.Add(cancel); root.Controls.Add(buttons, 0, 2); root.SetColumnSpan(buttons, 2);
        Controls.Add(root); AcceptButton = ok; CancelButton = cancel;
    }
}
