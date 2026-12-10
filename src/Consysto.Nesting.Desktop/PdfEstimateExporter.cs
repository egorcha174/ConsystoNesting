using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Consysto.Nesting.Desktop;

internal static class PdfEstimateExporter
{
    public static async Task ExportHtmlToPdfAsync(string pdfPath, string html)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdfPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(html);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(pdfPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string userDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Consysto", "Nesting", "WebView2Pdf");
        Directory.CreateDirectory(userDataDir);

        using var host = new Form
        {
            ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            Size = new Size(1200, 900)
        };
        using var web = new WebView2 { Dock = DockStyle.Fill };
        host.Controls.Add(web);
        host.CreateControl();

        var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
        await web.EnsureCoreWebView2Async(env);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNavCompleted(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            web.CoreWebView2.NavigationCompleted -= OnNavCompleted;
            tcs.TrySetResult(e.IsSuccess);
        }
        web.CoreWebView2.NavigationCompleted += OnNavCompleted;
        web.CoreWebView2.NavigateToString(html);

        bool ok = await tcs.Task;
        if (!ok)
            throw new InvalidOperationException(AppLoc.T("Не удалось подготовить страницу сметы для печати в PDF.", "Failed to prepare estimate HTML for PDF export."));

        var printSettings = web.CoreWebView2.Environment.CreatePrintSettings();
        printSettings.Orientation = CoreWebView2PrintOrientation.Landscape;
        printSettings.ShouldPrintBackgrounds = true;
        printSettings.ShouldPrintHeaderAndFooter = false;
        printSettings.MarginTop = 0.4;
        printSettings.MarginBottom = 0.4;
        printSettings.MarginLeft = 0.4;
        printSettings.MarginRight = 0.4;

        bool printed = await web.CoreWebView2.PrintToPdfAsync(pdfPath, printSettings);
        if (!printed)
            throw new InvalidOperationException(AppLoc.T("WebView2 не смог сохранить PDF-файл.", "WebView2 failed to save the PDF file."));
    }
}
