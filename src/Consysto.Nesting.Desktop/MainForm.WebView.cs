using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Consysto.FlatPattern.Geometry;
using Consysto.Nesting.Core;
using Consysto.Nesting.Rendering;
using Consysto.Shared;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace Consysto.Nesting.Desktop;

internal sealed partial class MainForm
{
    private WebView2? webView;
    private System.Windows.Forms.Timer? webThemeTimer;
    private readonly NestingWebState webStateBuilder = new();
    private readonly JsonSerializerOptions webJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private sealed record PendingLayerRequest(
        DxfLayerInspection Inspection,
        TaskCompletionSource<(bool Applied, bool ApplyForBatch, Dictionary<string, LayerOperation> Assignments)?> Tcs);
    private readonly Dictionary<string, PendingLayerRequest> pendingLayerRequests = new();
    private int layerRequestSeq;

    private bool webActive;
    private bool webReady;
    private bool webRevealed;
    private bool webIsSingleSheetBusy;
    private string webProgressStage = "";
    private string webProgressElapsed = "";
    private string webProgressLimit = "";
    private bool pendingFitSheet;
    private bool pendingFitSelection;
    private bool? lastSentDark;
    private string? lastSentPalette;
    private string? lastSentThemeId;

    private const string WebVirtualHost = "nesting.consysto.local";
    private string? activeWebTempDir;
    private string? activeWebHostHtmlFile;

    private static string WebViewDataDirectory =>
        Environment.GetEnvironmentVariable("CONSYSTO_WEBVIEW_DIR")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Consysto", "Nesting", "WebView2");

    private async Task InitializeWebHostSafelyAsync()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("CONSYSTO_NO_WEBVIEW"), "1", StringComparison.Ordinal))
            return;

        try
        {
            await InitializeWebHostCoreAsync(WebViewDataDirectory);
        }
        catch (Exception firstEx)
        {
            // A running instance (or test runner) from another binary path can lock the shared UserDataFolder.
            // Retry with a per-process folder so side-by-side windows still open the modern Caramel UI.
            try
            {
                string fallbackDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Consysto", "Nesting", $"WebView2_tmp_{Environment.ProcessId}");
                activeWebTempDir = fallbackDir;
                await InitializeWebHostCoreAsync(fallbackDir);
            }
            catch (Exception secondEx)
            {
                webActive = false;
                webReady = false;
                if (startupSplash != null && !IsDisposed)
                    startupSplash.Visible = false;
                LogWebViewError($"Primary: {firstEx}\nRetry: {secondEx}");
            }
        }
    }

    private static void LogWebViewError(string details)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Consysto", "Nesting");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "webview-errors.log"), $"{DateTimeOffset.Now:O}\n{details}\n\n");
        }
        catch { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task InitializeWebHostCoreAsync(string userDataDirectory)
    {
        bool bootDark = ResolveDarkTheme();
        var web = new WebView2
        {
            Dock = DockStyle.Fill,
            Bounds = ClientRectangle,
            Visible = false,
            DefaultBackgroundColor = ResolveCaramelColors(bootDark).Page
        };
        Controls.Add(web);
        web.SendToBack();
        var env = await CoreWebView2Environment.CreateAsync(null, userDataDirectory);
        if (IsDisposed) { Controls.Remove(web); web.Dispose(); return; }

        try
        {
            await web.EnsureCoreWebView2Async(env);
        }
        catch
        {
            Controls.Remove(web);
            web.Dispose();
            throw;
        }
        if (IsDisposed) { Controls.Remove(web); web.Dispose(); return; }

        web.CoreWebView2.Settings.IsWebMessageEnabled = true;
        web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        web.CoreWebView2.Settings.AreDevToolsEnabled = false;
        web.CoreWebView2.Settings.IsStatusBarEnabled = false;
        web.CoreWebView2.Settings.IsZoomControlEnabled = false;
        web.AllowExternalDrop = true;

        web.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
        web.CoreWebView2.NavigationStarting += OnWebNavigationStarting;
        web.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        web.CoreWebView2.NavigationCompleted += (_, args) =>
        {
            if (!args.IsSuccess || IsDisposed) return;
            RevealWebView();
        };

        webThemeTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        webThemeTimer.Tick += (_, _) => { if (Visible && webReady) SendWebTheme(force: false); };

        webView = web;

        string html = LoadWorkspaceHtml(bootDark);
        try
        {
            string hostDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Consysto", "Nesting", "ui-host");
            Directory.CreateDirectory(hostDir);
            string fileName = $"workspace_{Environment.ProcessId}.html";
            string hostFile = Path.Combine(hostDir, fileName);
            File.WriteAllText(hostFile, html, System.Text.Encoding.UTF8);
            activeWebHostHtmlFile = hostFile;
            web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                WebVirtualHost, hostDir, CoreWebView2HostResourceAccessKind.Allow);
            web.CoreWebView2.Navigate($"https://{WebVirtualHost}/{fileName}");
        }
        catch
        {
            web.CoreWebView2.NavigateToString(html);
        }
    }

    private void SyncWebViewBounds()
    {
        if (IsDisposed || webView == null || !webActive || WindowState == FormWindowState.Minimized) return;
        webView.Dock = DockStyle.Fill;
        webView.Bounds = ClientRectangle;
        PerformLayout();
        if (IsHandleCreated)
        {
            BeginInvoke(() =>
            {
                if (IsDisposed || webView == null || !webActive || WindowState == FormWindowState.Minimized) return;
                webView.Bounds = ClientRectangle;
                if (webReady && webView.CoreWebView2 != null)
                    _ = webView.CoreWebView2.ExecuteScriptAsync("window.dispatchEvent(new Event('resize'));");
            });
        }
    }

    private void StopWebHost()
    {
        try { webThemeTimer?.Stop(); webThemeTimer?.Dispose(); } catch { }
        foreach (var pending in pendingLayerRequests.Values)
            pending.Tcs.TrySetResult(null);
        pendingLayerRequests.Clear();
        if (!string.IsNullOrEmpty(activeWebHostHtmlFile))
        {
            try { if (File.Exists(activeWebHostHtmlFile)) File.Delete(activeWebHostHtmlFile); } catch { }
            activeWebHostHtmlFile = null;
        }
        if (!string.IsNullOrEmpty(activeWebTempDir))
        {
            try { webView?.Dispose(); } catch { }
            try { Directory.Delete(activeWebTempDir, true); } catch { }
        }
    }

    private static string LoadWorkspaceHtml(bool dark)
    {
        var asm = typeof(MainForm).Assembly;
        static string ReadRes(System.Reflection.Assembly a, string name)
        {
            using var s = a.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Missing UI resource: {name}");
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }

        string html = ReadRes(asm, "Nesting.Workspace.html");
        string css = ReadRes(asm, "Nesting.workspace.css");
        string i18n = ReadRes(asm, "Nesting.i18n.js");
        string js = ReadRes(asm, "Nesting.workspace.js");

        html = CaramelUi.Inject(html, asm);
        html = html.Replace("<!--APP_CSS-->", css);
        html = html.Replace("<!--APP_I18N-->", i18n);
        html = html.Replace("<!--APP_JS-->", js);

        string themeAttr = dark ? "dark" : "light";
        string palette = CaramelUi.Palette;
        html = html.Replace(
            "<html lang=\"ru\">",
            $"<html lang=\"ru\" data-theme=\"{themeAttr}\" data-palette=\"{palette}\" style=\"color-scheme:{themeAttr}\">");

        if (CaramelUi.CustomTheme is CaramelUi.Theme customTheme)
        {
            var dict = dark ? customTheme.Dark : customTheme.Light;
            var cssVars = new StringBuilder("<style id=\"cn-boot-custom\">:root{");
            foreach (var kv in dict)
                cssVars.Append($"--cu-{kv.Key}:{kv.Value};");
            cssVars.Append("}</style>\n</head>");
            html = html.Replace("</head>", cssVars.ToString());
        }
        return html;
    }

    private void RevealWebView()
    {
        if (IsDisposed || webView == null || webRevealed) return;
        webRevealed = true;
        webReady = true;
        webActive = true;
        webStateBuilder.ResetSentVariants();
        webView.Dock = DockStyle.Fill;
        webView.Bounds = ClientRectangle;
        webView.Visible = true;
        webView.BringToFront();
        if (startupSplash != null) startupSplash.Visible = false;
        if (legacyRoot != null) legacyRoot.Visible = false;
        SyncWebViewBounds();
        SendWebTheme(force: true);
        SendWebState();
        webThemeTimer?.Start();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private (Color Page, Color Panel, Color Ink, Color Ink2, Color Accent) ResolveCaramelColors(bool dark)
    {
        if (CaramelUi.CustomTheme is CaramelUi.Theme ct)
        {
            var d = dark ? ct.Dark : ct.Light;
            static Color Parse(IReadOnlyDictionary<string, string> m, string key, Color fallback) =>
                m.TryGetValue(key, out var hex) ? ColorTranslator.FromHtml(hex) : fallback;
            var pal = CaramelPalette.Current(dark);
            return (
                Parse(d, "page", pal.Page),
                Parse(d, "panel", pal.Panel),
                Parse(d, "ink", pal.Ink),
                Parse(d, "ink-2", pal.Ink2),
                Parse(d, "accent", pal.Accent));
        }
        var p = CaramelPalette.Current(dark);
        return (p.Page, p.Panel, p.Ink, p.Ink2, p.Accent);
    }

    private void ApplyNativeWindowTheme(bool dark)
    {
        var c = ResolveCaramelColors(dark);
        BackColor = c.Page;
        if (webView != null && !webView.IsDisposed)
        {
            try { webView.DefaultBackgroundColor = c.Page; } catch { }
        }
        if (IsHandleCreated)
        {
            int useDark = dark ? 1 : 0;
            if (DwmSetWindowAttribute(Handle, 20, ref useDark, sizeof(int)) != 0)
                DwmSetWindowAttribute(Handle, 19, ref useDark, sizeof(int));
        }
    }

    private Panel BuildStartupSplash((Color Page, Color Panel, Color Ink, Color Ink2, Color Accent) colors)
    {
        var splash = new Panel { Dock = DockStyle.Fill, BackColor = colors.Page };
        var card = new TableLayoutPanel
        {
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = colors.Page,
            Padding = new Padding(24, 18, 24, 18)
        };
        var accentBar = new Panel
        {
            Size = new Size(44, 4),
            BackColor = colors.Accent,
            Anchor = AnchorStyles.None,
            Margin = new Padding(0, 0, 0, 10)
        };
        var titleLbl = new Label
        {
            AutoSize = true,
            Text = "Consysto Nesting",
            Font = new Font("Segoe UI Semibold", 15f),
            ForeColor = colors.Ink,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.None,
            Margin = new Padding(0, 0, 0, 4)
        };
        var subLbl = new Label
        {
            AutoSize = true,
            Text = AppLoc.T("Загрузка интерфейса…", "Loading interface…"),
            Font = new Font("Segoe UI", 9.5f),
            ForeColor = colors.Ink2,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.None
        };
        card.Controls.Add(accentBar, 0, 0);
        card.Controls.Add(titleLbl, 0, 1);
        card.Controls.Add(subLbl, 0, 2);
        splash.Controls.Add(card);
        void CenterCard()
        {
            card.Location = new Point(
                Math.Max(0, (splash.ClientSize.Width - card.Width) / 2),
                Math.Max(0, (splash.ClientSize.Height - card.Height) / 2));
        }
        splash.Resize += (_, _) => CenterCard();
        splash.Layout += (_, _) => CenterCard();
        return splash;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OnWebNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Uri) || e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            e.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            e.Uri.StartsWith($"https://{WebVirtualHost}/", StringComparison.OrdinalIgnoreCase))
            return;

        e.Cancel = true;
        if (!e.Uri.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            string localPath = new Uri(e.Uri).LocalPath;
            BeginInvoke(async () => await HandleDroppedPathsAsync(new[] { localPath }, 1));
        }
        catch { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var raw = e.WebMessageAsJson;
        if (CaramelUi.TryHandle(raw))
        {
            SendWebTheme(force: true);
            preview.Invalidate();
            return;
        }

        JsonElement root;
        try { root = JsonDocument.Parse(raw).RootElement.Clone(); }
        catch { return; }

        if (root.ValueKind != JsonValueKind.Object) return;
        string? type = root.TryGetProperty("type", out var tp) ? tp.GetString() : null;
        if (type == "ui.ready")
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                RevealWebView();
                SendWebTheme(force: true);
                SendWebState();
                StartBackgroundUpdateCheck();
            });
            return;
        }

        if (type == "file.drop")
        {
            var droppedPaths = new List<string>();
            if (e.AdditionalObjects != null)
            {
                foreach (var obj in e.AdditionalObjects)
                {
                    if (obj is CoreWebView2File wvFile && !string.IsNullOrWhiteSpace(wvFile.Path))
                        droppedPaths.Add(wvFile.Path);
                    else if (obj is CoreWebView2FileSystemHandle wvHandle && !string.IsNullOrWhiteSpace(wvHandle.Path))
                        droppedPaths.Add(wvHandle.Path);
                }
            }
            int expectedCount = root.TryGetProperty("count", out var cntProp) && cntProp.ValueKind == JsonValueKind.Number
                ? cntProp.GetInt32()
                : droppedPaths.Count;
            if (IsHandleCreated)
                BeginInvoke(async () => { if (!IsDisposed) await HandleDroppedPathsAsync(droppedPaths, expectedCount); });
            return;
        }

        if (type != "act") return;
        string act = root.TryGetProperty("act", out var ap) && ap.ValueKind == JsonValueKind.String
            ? ap.GetString() ?? ""
            : "";

        if (IsHandleCreated)
            BeginInvoke(() => { if (!IsDisposed) _ = ProcessWebActionAsync(act, root); });
    }

    private bool ResolveDarkTheme()
    {
        if (string.Equals(uiSettings.ThemeMode, "dark", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(uiSettings.ThemeMode, "light", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v) return v == 0;
        }
        catch { }
        return false;
    }

    private void SendWebTheme(bool force)
    {
        if (!webReady || webView == null) return;
        bool dark = ResolveDarkTheme();
        string palette = CaramelUi.Palette;
        string themeId = CaramelUi.CustomTheme?.Id ?? "";
        if (!force && lastSentDark == dark && lastSentPalette == palette && lastSentThemeId == themeId) return;
        lastSentDark = dark;
        lastSentPalette = palette;
        lastSentThemeId = themeId;
        ApplyNativeWindowTheme(dark);
        PostWebJson(CaramelUi.ThemeMessage(dark));
    }

    private void SendWebState()
    {
        if (!webReady || webView == null || IsDisposed) return;
        var shown = ResolveShownLayout();
        var opts = new NestingOptions((double)width.Value, (double)height.Value, (double)gap.Value, (double)margin.Value);
        int rotStep = angleSelector.SelectedIndex switch { 1 => 45, 2 => 30, 3 => 15, 4 => 1, _ => 90 };

        webStateBuilder.KitFillState = BuildKitFillUiSnapshot();
        string mcpPath = ResolveMcpExePath();
        webStateBuilder.McpState = new McpUiSnapshot(
            uiSettings.McpEnabled, uiSettings.McpAllowDirectControl,
            IsIpcRunning, IpcPipeName, mcpPath, File.Exists(mcpPath));
        webStateBuilder.ViewingProposal = activeOptimization == null && workspace.Pending != null && showingProposalPreview;
        webStateBuilder.AutoGapMarginManual = manualGapMarginOverride;
        SyncStockConfigsFromParts();
        webStateBuilder.StockConfigs = stockGroupConfigs;
        var payload = webStateBuilder.BuildStatePayload(
            session, workspace, preview, uiSettings, parts, layerMaps, shown,
            currentSheet, opts, rotStep, effortSelector.SelectedIndex,
            activeOptimization != null, webIsSingleSheetBusy, status.Text,
            webProgressStage, webProgressElapsed, webProgressLimit,
            pendingFitSheet, pendingFitSelection);

        pendingFitSheet = false;
        pendingFitSelection = false;
        PostWebObject(payload);
    }

    private void SendWebProgressTick()
    {
        if (!webReady || webView == null || IsDisposed) return;
        PostWebObject(new
        {
            type = "progress",
            elapsed = webProgressElapsed,
            limit = webProgressLimit,
            stage = webProgressStage,
            statusText = status.Text,
            isSingleSheet = webIsSingleSheetBusy
        });
    }

    private void SendWebToast(string text, string kind = "info")
    {
        status.Text = text;
        if (!webReady || webView == null || IsDisposed) return;
        PostWebObject(new { type = "toast", text, kind });
    }

    private void PostWebObject(object payload) =>
        PostWebJson(JsonSerializer.Serialize(payload, webJsonOptions));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PostWebJson(string json)
    {
        try
        {
            if (webView?.CoreWebView2 != null && !IsDisposed)
                webView.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch { }
    }

    private async Task ProcessWebActionAsync(string act, JsonElement payload)
    {
        static double GetDouble(JsonElement el, string name, double fallback = 0) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : fallback;
        static int GetInt(JsonElement el, string name, int fallback = 0) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : fallback;
        static bool GetBool(JsonElement el, string name, bool fallback = false) =>
            el.TryGetProperty(name, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False) ? p.GetBoolean() : fallback;
        static string GetStr(JsonElement el, string name, string fallback = "") =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? fallback : fallback;
        static CadGeometryOps.SceneTarget? TryReadSceneTarget(JsonElement el)
        {
            if (!el.TryGetProperty("target", out var t) || t.ValueKind != JsonValueKind.Object)
                return null;
            bool isG = GetBool(t, "isG", false);
            Guid gid = Guid.TryParse(GetStr(t, "gid", ""), out var parsed) ? parsed : Guid.Empty;
            int pi = GetInt(t, "pi", -1);
            int ei = GetInt(t, "ei", -1);
            int si = GetInt(t, "si", 0);
            return new CadGeometryOps.SceneTarget(isG, gid, pi, ei, si);
        }

        bool EnsureLicenseUnlocked()
        {
            if (LicenseManager.Unlocked) return true;
            PostWebObject(new { type = "openLicenseModal", message = LicenseManager.Describe() });
            return false;
        }

        try
        {
            switch (act)
            {
                case "newProject":
                    ClearProject(skipConfirm: true);
                    return;

                case "openProject":
                    if (!EnsureLicenseUnlocked()) return;
                    OpenProject();
                    return;

                case "openLxds":
                    if (!EnsureLicenseUnlocked()) return;
                    OpenLxdsProject();
                    return;

                case "openNsp":
                    if (!EnsureLicenseUnlocked()) return;
                    OpenNspProject();
                    return;

                case "openPwj5":
                    if (!EnsureLicenseUnlocked()) return;
                    OpenPwj5Project();
                    return;

                case "importDxf":
                {
                    if (!EnsureLicenseUnlocked()) return;
                    using var dlg = new OpenFileDialog
                    {
                        Filter = AppLoc.T("Поддерживаемые детали (*.dxf;*.ipt)|*.dxf;*.ipt|DXF (*.dxf)|*.dxf|Inventor (*.ipt)|*.ipt", "Supported Parts (*.dxf;*.ipt)|*.dxf;*.ipt|DXF (*.dxf)|*.dxf|Inventor (*.ipt)|*.ipt"),
                        Multiselect = true,
                        Title = AppLoc.T("Импорт деталей", "Import Parts")
                    };
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                        await ImportFilesInteractiveAsync(dlg.FileNames);
                    return;
                }

                case "saveProject":
                    if (!EnsureLicenseUnlocked()) return;
                    SaveProject();
                    return;

                case "editLayers":
                    if (!EnsureLicenseUnlocked()) return;
                    await EditLayersInteractiveAsync();
                    return;

                case "exportDxf":
                    if (!EnsureLicenseUnlocked()) return;
                    Export();
                    SendWebState();
                    return;

                case "exportLxds":
                    if (!EnsureLicenseUnlocked()) return;
                    ExportLxds();
                    SendWebState();
                    return;

                case "exportNsp":
                    if (!EnsureLicenseUnlocked()) return;
                    ExportNsp();
                    SendWebState();
                    return;

                case "exportPwj5":
                    if (!EnsureLicenseUnlocked()) return;
                    ExportPwj5();
                    SendWebState();
                    return;

                case "savePng":
                    if (!EnsureLicenseUnlocked()) return;
                    SavePreview();
                    SendWebState();
                    return;

                case "exportTable":
                    if (!EnsureLicenseUnlocked()) return;
                    ExportNumberingTable();
                    SendWebState();
                    return;

                case "exportProductionReport":
                    if (!EnsureLicenseUnlocked()) return;
                    ExportProductionReport();
                    SendWebState();
                    return;

                case "getCostEstimate":
                    SendCostEstimate();
                    return;

                case "updateCostSettings":
                    UpdateCostSettingsFromPayload(payload);
                    SendCostEstimate();
                    return;

                case "resetCostPriceList":
                    uiSettings.CostPriceList = CostCalculatorSettings.Default.PriceList.ToList();
                    uiSettings.Save();
                    SendCostEstimate();
                    SendWebToast(AppLoc.T("Прайс-лист сброшен к значениям по умолчанию.", "Price list reset to defaults."));
                    return;

                case "fillRatesFromMachineHour":
                {
                    UpdateCostSettingsFromPayload(payload);
                    var generated = CostCalculator.GeneratePriceListFromMachineHour(
                        uiSettings.CostPriceList,
                        uiSettings.LaserPowerKw,
                        uiSettings.LaserAssistGas,
                        uiSettings.CostMachineHourRate,
                        uiSettings.CuttingDynamicsFactor,
                        uiSettings.CostGasCostPerHour);
                    uiSettings.CostPriceList = generated.ToList();
                    uiSettings.Save();
                    SendCostEstimate();
                    SendWebToast(AppLoc.T(
                        $"Тарифы пересчитаны из машино-часа ({uiSettings.CostMachineHourRate:0.##} {uiSettings.CostCurrencySymbol}/ч, {uiSettings.LaserPowerKw:0.#} кВт).",
                        $"Rates recalculated from machine-hour ({uiSettings.CostMachineHourRate:0.##} {uiSettings.CostCurrencySymbol}/h, {uiSettings.LaserPowerKw:0.#} kW)."));
                    return;
                }

                case "updateReportHeader":
                    UpdateReportHeaderFromPayload(payload);
                    SendCostEstimate();
                    return;

                case "saveCompanyProfile":
                {
                    string role = GetStr(payload, "role", "both");
                    string name = GetStr(payload, "name", "").Trim();
                    if (string.IsNullOrEmpty(name))
                    {
                        SendWebToast(AppLoc.T("Укажите название организации.", "Specify company name."), "warn");
                        return;
                    }
                    var profile = CompanyDirectoryStore.Upsert(new CompanyProfile(
                        GetStr(payload, "id", ""),
                        role is "contractor" or "customer" or "both" ? role : "both",
                        name,
                        GetStr(payload, "innKpp", ""),
                        GetStr(payload, "address", ""),
                        GetStr(payload, "phone", ""),
                        GetStr(payload, "email", ""),
                        GetStr(payload, "contactPerson", ""),
                        GetStr(payload, "bankDetails", "")));
                    string target = GetStr(payload, "assignAs", "");
                    if (target == "contractor") uiSettings.ReportContractorId = profile.Id;
                    else if (target == "customer") uiSettings.ReportCustomerId = profile.Id;
                    uiSettings.Save();
                    SendCostEstimate();
                    SendWebToast(AppLoc.T($"Реквизиты «{profile.Name}» сохранены.", $"Company \"{profile.Name}\" saved."));
                    return;
                }

                case "deleteCompanyProfile":
                {
                    string id = GetStr(payload, "id", "").Trim();
                    if (!string.IsNullOrEmpty(id) && CompanyDirectoryStore.Delete(id))
                    {
                        if (string.Equals(uiSettings.ReportContractorId, id, StringComparison.OrdinalIgnoreCase))
                            uiSettings.ReportContractorId = "";
                        if (string.Equals(uiSettings.ReportCustomerId, id, StringComparison.OrdinalIgnoreCase))
                            uiSettings.ReportCustomerId = "";
                        uiSettings.Save();
                        SendCostEstimate();
                        SendWebToast(AppLoc.T("Организация удалена из базы.", "Company deleted from directory."));
                    }
                    return;
                }

                case "exportPriceList":
                    ExportPriceListDialog();
                    return;

                case "importPriceList":
                    ImportPriceListDialog();
                    return;

                case "exportCostXlsx":
                    if (!EnsureLicenseUnlocked()) return;
                    ExportCostEstimateXlsx();
                    return;

                case "exportCostPdf":
                    if (!EnsureLicenseUnlocked()) return;
                    await ExportCostEstimatePdfAsync();
                    return;

                case "testFileNameTemplate":
                {
                    string sample = GetStr(payload, "sampleName", "");
                    var tpls = new List<string>();
                    if (payload.TryGetProperty("templates", out var tEl) && tEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in tEl.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                                tpls.Add(item.GetString()!.Trim());
                    }
                    var parsed = FileNameMetadataParser.Parse(sample, tpls);
                    PostWebObject(new { type = "fileNameTestResult", result = parsed });
                    return;
                }

                case "reparseFileNames":
                {
                    if (parts.Count == 0)
                    {
                        SendWebToast(AppLoc.T("Нет загруженных деталей.", "No parts loaded."));
                        return;
                    }
                    var tpls = new List<string>();
                    if (payload.TryGetProperty("templates", out var tEl) && tEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in tEl.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                                tpls.Add(item.GetString()!.Trim());
                    }
                    IReadOnlyList<string> activeTpls = tpls.Count > 0 ? tpls : uiSettings.FileNameTemplates;
                    var refMap = new Dictionary<PartDefinition, PartDefinition>(ReferenceEqualityComparer.Instance);
                    int updated = 0, bendsUpdated = 0;
                    for (int i = 0; i < parts.Count; i++)
                    {
                        var old = parts[i];
                        string src = string.IsNullOrWhiteSpace(old.SourcePath) || old.SourcePath.StartsWith("embedded://", StringComparison.OrdinalIgnoreCase)
                            ? old.Name
                            : old.SourcePath;
                        var parsed = FileNameMetadataParser.Parse(src, activeTpls);
                        string nextMat = IsUnspecifiedMaterial(old.Material) && parsed.Material != null ? parsed.Material : old.Material;
                        double nextThk = old.ThicknessMm <= 0 && parsed.ThicknessMm is > 0 ? parsed.ThicknessMm.Value : old.ThicknessMm;
                        int nextBends = parsed.BendCount is >= 0 ? parsed.BendCount.Value : old.BendCount;
                        if (string.Equals(nextMat, old.Material, StringComparison.Ordinal) &&
                            Math.Abs(nextThk - old.ThicknessMm) < 1e-4 &&
                            nextBends == old.BendCount)
                            continue;
                        var next = old with { Material = nextMat, ThicknessMm = nextThk, BendCount = nextBends };
                        parts[i] = next;
                        refMap[old] = next;
                        CarryKitBaseOnReplace(old, next);
                        if (nextBends != old.BendCount) bendsUpdated++;
                        updated++;
                    }
                    if (refMap.Count > 0 && result != null)
                    {
                        foreach (var sh in result.Sheets)
                        {
                            for (int k = 0; k < sh.Placements.Count; k++)
                            {
                                var pl = sh.Placements[k];
                                if (refMap.TryGetValue(pl.Part, out var nextPart))
                                    sh.Placements[k] = pl with { Part = nextPart };
                            }
                        }
                    }
                    if (updated > 0)
                    {
                        SyncStockConfigsFromParts();
                        UpdateList();
                    }
                    SendWebToast(updated > 0
                        ? AppLoc.T($"Обновлено деталей: {updated} (гибы: {bendsUpdated}).", $"Updated {updated} part(s) (bends: {bendsUpdated}).")
                        : AppLoc.T("Новых совпадений по шаблонам не найдено.", "No new matches found for current templates."));
                    SendWebState();
                    return;
                }

                case "setEngraving":
                    uiSettings.EngravePartNumbers = GetBool(payload, "enabled", uiSettings.EngravePartNumbers);
                    uiSettings.EngraveMinSideMm = Math.Clamp(GetDouble(payload, "minSideMm", uiSettings.EngraveMinSideMm), 0, 2000);
                    uiSettings.EngraveTextHeightMm = Math.Clamp(GetDouble(payload, "textHeightMm", uiSettings.EngraveTextHeightMm), 3, 40);
                    uiSettings.Save();
                    SendWebState();
                    return;

                case "optimize":
                    if (!EnsureLicenseUnlocked()) return;
                    await RunOptimizeAsync(skipConfirm: true);
                    return;

                case "optimizeSheet":
                {
                    if (!EnsureLicenseUnlocked()) return;
                    int targetSheet = GetInt(payload, "sheet", currentSheet);
                    SelectSheetFromThumbnail(targetSheet);
                    await OptimizeCurrentSheetAsync();
                    return;
                }

                case "stopOptimize":
                    activeOptimization?.Cancel();
                    SendWebToast(AppLoc.T("Остановка оптимизации...", "Stopping optimization..."));
                    return;

                case "simpleNest":
                    if (!EnsureLicenseUnlocked()) return;
                    Calculate();
                    pendingFitSheet = true;
                    SendWebState();
                    return;

                case "consolidate":
                    if (!EnsureLicenseUnlocked()) return;
                    ConsolidateIdenticalParts();
                    return;

                case "setSheetOptions":
                {
                    double prevGap = (double)gap.Value;
                    double prevMargin = (double)margin.Value;
                    double nextGap = Math.Clamp(GetDouble(payload, "gap", 8), (double)gap.Minimum, (double)gap.Maximum);
                    double nextMargin = Math.Clamp(GetDouble(payload, "margin", 10), (double)margin.Minimum, (double)margin.Maximum);
                    syncingSheetControls = true;
                    try
                    {
                        width.Value = (decimal)Math.Clamp(GetDouble(payload, "width", 3000), (double)width.Minimum, (double)width.Maximum);
                        height.Value = (decimal)Math.Clamp(GetDouble(payload, "height", 1500), (double)height.Minimum, (double)height.Maximum);
                        gap.Value = (decimal)nextGap;
                        margin.Value = (decimal)nextMargin;
                        SyncPresetSelectionToCurrentSize();
                    }
                    finally { syncingSheetControls = false; }
                    if (Math.Abs(nextGap - prevGap) > 1e-4 || Math.Abs(nextMargin - prevMargin) > 1e-4)
                    {
                        double domThk = LaserGapMarginRecommendations.ResolveDominantThicknessMm(parts, result, currentSheet);
                        var (recG, recM) = LaserGapMarginRecommendations.Recommend(domThk > 0 ? domThk : 3.0);
                        bool matchesRec = Math.Abs(nextGap - recG) <= 1e-4 && Math.Abs(nextMargin - recM) <= 1e-4;
                        manualGapMarginOverride = !matchesRec;
                    }
                    OnSheetOptionsChanged();
                    pendingFitSheet = true;
                    SendWebState();
                    return;
                }

                case "applyAutoGapMargin":
                {
                    manualGapMarginOverride = false;
                    bool changed = TryApplyAutoGapMargin(force: true, out double appliedThk);
                    if (changed) OnSheetOptionsChanged();
                    SendWebToast(AppLoc.T(
                        $"Автоподбор для {appliedThk:0.#} мм: зазор {(double)gap.Value:0.#} мм, отступ {(double)margin.Value:0.#} мм.",
                        $"Auto spacing for {appliedThk:0.#} mm: gap {(double)gap.Value:0.#} mm, margin {(double)margin.Value:0.#} mm."));
                    SendWebState();
                    return;
                }

                case "rotateSheet":
                {
                    if (activeOptimization != null || preview.ReviewMode) return;
                    bool clockwise = GetBool(payload, "clockwise", true);
                    if (result != null && result.Sheets.Count > 0)
                    {
                        preview.RotateSheets90(clockwise);
                        bool syncedAnyFromSheets = false;
                        foreach (var sh in result.Sheets)
                        {
                            if (IsUnspecifiedMaterial(sh.Material) || sh.ThicknessMm <= 0) continue;
                            var cfg = GetOrCreateStockConfig(sh.Material, sh.ThicknessMm);
                            var so = result.OptionsFor(sh);
                            cfg.WidthMm = so.SheetWidthMm;
                            cfg.HeightMm = so.SheetHeightMm;
                            syncedAnyFromSheets = true;
                        }
                        if (!syncedAnyFromSheets)
                        {
                            foreach (var cfg in stockGroupConfigs.Values)
                                (cfg.WidthMm, cfg.HeightMm) = (cfg.HeightMm, cfg.WidthMm);
                        }
                        var curOpt = result.OptionsFor(currentSheet);
                        syncingSheetControls = true;
                        try
                        {
                            width.Value = (decimal)Math.Clamp(curOpt.SheetWidthMm, (double)width.Minimum, (double)width.Maximum);
                            height.Value = (decimal)Math.Clamp(curOpt.SheetHeightMm, (double)height.Minimum, (double)height.Maximum);
                            SyncPresetSelectionToCurrentSize();
                        }
                        finally { syncingSheetControls = false; }
                        pendingFitSheet = true;
                        SendWebState();
                    }
                    else
                    {
                        syncingSheetControls = true;
                        try
                        {
                            decimal oldW = width.Value;
                            width.Value = Math.Clamp(height.Value, width.Minimum, width.Maximum);
                            height.Value = Math.Clamp(oldW, height.Minimum, height.Maximum);
                            SyncPresetSelectionToCurrentSize();
                        }
                        finally { syncingSheetControls = false; }
                        foreach (var cfg in stockGroupConfigs.Values)
                            (cfg.WidthMm, cfg.HeightMm) = (cfg.HeightMm, cfg.WidthMm);
                        pendingFitSheet = true;
                        SendWebToast(AppLoc.T($"Ориентация листа: {(double)width.Value:0} × {(double)height.Value:0} мм", $"Sheet orientation: {(double)width.Value:0} × {(double)height.Value:0} mm"));
                        SendWebState();
                    }
                    return;
                }

                case "setOptimizeParams":
                {
                    int rot = GetInt(payload, "rotationStep", 90);
                    angleSelector.SelectedIndex = rot switch { 45 => 1, 30 => 2, 15 => 3, 1 => 4, _ => 0 };
                    int eff = Math.Clamp(GetInt(payload, "effortIndex", 1), 0, effortSelector.Items.Count - 1);
                    effortSelector.SelectedIndex = eff;
                    SendWebState();
                    return;
                }

                case "setKitFillOptions":
                {
                    string mode = GetStr(payload, "mode", uiSettings.NestMode);
                    uiSettings.NestMode = string.Equals(mode, "fillSheets", StringComparison.OrdinalIgnoreCase)
                        ? "fillSheets"
                        : "standard";
                    uiSettings.TargetSheetCount = Math.Clamp(GetInt(payload, "targetSheets", uiSettings.TargetSheetCount), 1, 100);
                    uiSettings.MaxKitCount = Math.Clamp(GetInt(payload, "maxKits", uiSettings.MaxKitCount), 0, 1000);
                    uiSettings.Save();
                    SendWebState();
                    return;
                }

                case "resetKitBase":
                {
                    ResetPartsToKitBase();
                    return;
                }

                case "setCorner":
                {
                    if (Enum.TryParse<PackingCornerPreference>(GetStr(payload, "corner", "Auto"), true, out var pref))
                    {
                        uiSettings.DefaultPackingCorner = pref;
                        uiSettings.Save();
                        SendWebState();
                    }
                    return;
                }

                case "toggleColorByPart":
                {
                    bool next = !uiSettings.ColorByPart;
                    uiSettings.ColorByPart = next;
                    uiSettings.Save();
                    preview.ColorByPart = next;
                    if (colorBtn != null) colorBtn.Checked = next;
                    preview.Invalidate();
                    SendWebState();
                    return;
                }

                case "toggleMergeAllLayers":
                {
                    uiSettings.MergeAllDxfLayersToCut = !uiSettings.MergeAllDxfLayersToCut;
                    uiSettings.Save();
                    SendWebToast(uiSettings.MergeAllDxfLayersToCut
                        ? AppLoc.T("Режим «Слить слои» включён: все слои DXF импортируются как резка (CUT).", "Merge layers ON: all DXF layers import as CUT.")
                        : AppLoc.T("Режим «Слить слои» выключен: для многослойных DXF будет открываться выбор слоёв.", "Merge layers OFF: multi-layer DXF will prompt for layer assignment."));
                    SendWebState();
                    return;
                }

                case "setLeftWidth":
                {
                    uiSettings.LeftPanelWidthPx = Math.Clamp(GetInt(payload, "width", 376), 310, 620);
                    uiSettings.Save();
                    return;
                }

                case "setRightWidth":
                {
                    uiSettings.RightPanelWidthPx = Math.Clamp(GetInt(payload, "width", 210), 170, 420);
                    uiSettings.Save();
                    return;
                }

                case "setDefaultMaterial":
                {
                    string mat = GetStr(payload, "material", "").Trim();
                    if (!string.IsNullOrEmpty(mat))
                    {
                        int updated = SetDefaultMaterial(mat);
                        SendWebState();
                        SendWebToast(updated > 0
                            ? AppLoc.T($"Материал по умолчанию: «{mat}» (обновлено деталей: {updated}).", $"Default material: \"{mat}\" ({updated} part(s) updated).")
                            : AppLoc.T($"Материал по умолчанию: «{mat}».", $"Default material: \"{mat}\"."));
                    }
                    return;
                }

                case "previewThemeMode":
                {
                    string mode = GetStr(payload, "themeMode", "system");
                    if (mode is "system" or "light" or "dark")
                    {
                        uiSettings.ThemeMode = mode;
                        SendWebTheme(force: true);
                    }
                    return;
                }

                case "previewLang":
                {
                    string lang = GetStr(payload, "language", "auto");
                    if (lang is "auto" or "ru" or "en")
                    {
                        uiSettings.Language = lang;
                        AppLoc.Apply(lang);
                        ApplyWindowLanguage();
                        SendWebState();
                    }
                    return;
                }

                case "saveSettings":
                {
                    string mode = GetStr(payload, "themeMode", "system");
                    if (mode is "system" or "light" or "dark") uiSettings.ThemeMode = mode;
                    string lang = GetStr(payload, "language", uiSettings.Language);
                    if (lang is "auto" or "ru" or "en")
                    {
                        uiSettings.Language = lang;
                        AppLoc.Apply(lang);
                        ApplyWindowLanguage();
                    }
                    uiSettings.MergeIdenticalPartsOnImport = GetBool(payload, "mergeOnImport", uiSettings.MergeIdenticalPartsOnImport);
                    uiSettings.MergeAllDxfLayersToCut = GetBool(payload, "mergeAllLayers", uiSettings.MergeAllDxfLayersToCut);
                    uiSettings.SoftDxfImport = GetBool(payload, "softDxfImport", uiSettings.SoftDxfImport);
                    uiSettings.AutoParseFileNames = GetBool(payload, "autoParseFileNames", uiSettings.AutoParseFileNames);
                    bool wasAutoGap = uiSettings.AutoGapMarginByThickness;
                    uiSettings.AutoGapMarginByThickness = GetBool(payload, "autoGapMarginByThickness", uiSettings.AutoGapMarginByThickness);
                    uiSettings.CheckForUpdatesAutomatically = GetBool(payload, "checkForUpdatesAutomatically", uiSettings.CheckForUpdatesAutomatically);
                    uiSettings.McpEnabled = GetBool(payload, "mcpEnabled", uiSettings.McpEnabled);
                    uiSettings.McpAllowDirectControl = GetBool(payload, "mcpAllowDirectControl", uiSettings.McpAllowDirectControl);
                    if (payload.TryGetProperty("fileNameTemplates", out var tplEl) && tplEl.ValueKind == JsonValueKind.Array)
                    {
                        var tpls = new List<string>();
                        foreach (var t in tplEl.EnumerateArray())
                        {
                            if (t.ValueKind == JsonValueKind.String)
                            {
                                string s = (t.GetString() ?? "").Trim();
                                if (!string.IsNullOrEmpty(s)) tpls.Add(s);
                            }
                        }
                        if (tpls.Count > 0) uiSettings.FileNameTemplates = tpls;
                    }
                    uiSettings.ColorByPart = GetBool(payload, "colorByPart", uiSettings.ColorByPart);
                    uiSettings.ContourStitchToleranceMm = Math.Clamp(GetDouble(payload, "stitchTol", uiSettings.ContourStitchToleranceMm), 0.0, 0.5);
                    uiSettings.DuplicateGeometryToleranceMm = Math.Clamp(GetDouble(payload, "dupTol", uiSettings.DuplicateGeometryToleranceMm), 0.0, 2.0);
                    if (Enum.TryParse<PackingCornerPreference>(GetStr(payload, "cornerPreference", "Auto"), true, out var pref))
                        uiSettings.DefaultPackingCorner = pref;
                    uiSettings.LxdsRotateToPortrait = GetBool(payload, "lxdsRotateToPortrait", uiSettings.LxdsRotateToPortrait);
                    uiSettings.LxdsEngraveChannelPort = Math.Clamp(GetInt(payload, "lxdsEngraveChannelPort", uiSettings.LxdsEngraveChannelPort), 1, 15);
                    var pwjOrigin = (Pwj5OriginCorner)GetInt(payload, "pwj5OriginCorner", (int)uiSettings.Pwj5OriginCorner);
                    if (Enum.IsDefined(pwjOrigin))
                        uiSettings.Pwj5OriginCorner = pwjOrigin;
                    bool wasShowRemnants = uiSettings.ShowRemnants;
                    uiSettings.ShowRemnants = GetBool(payload, "showRemnants", uiSettings.ShowRemnants);
                    uiSettings.CutRemnants = GetBool(payload, "cutRemnants", uiSettings.CutRemnants);
                    uiSettings.MinimumRemnantDimensionMm = Math.Clamp(GetDouble(payload, "minRemnantDim", uiSettings.MinimumRemnantDimensionMm), 10, 10000);
                    uiSettings.ShowGrid = GetBool(payload, "showGrid", uiSettings.ShowGrid);
                    uiSettings.GridMultiple = Math.Clamp(GetInt(payload, "gridMultiple", uiSettings.GridMultiple), 1, 50);
                    uiSettings.SnapToGrid = GetBool(payload, "snapToGrid", uiSettings.SnapToGrid);
                    uiSettings.SnapToEdges = GetBool(payload, "snapToEdges", uiSettings.SnapToEdges);
                    double lp = GetDouble(payload, "laserPowerKw", uiSettings.LaserPowerKw);
                    if (lp > 0) uiSettings.LaserPowerKw = Math.Clamp(lp, 0.5, 30.0);
                    int ag = GetInt(payload, "assistGas", (int)uiSettings.LaserAssistGas);
                    if (Enum.IsDefined(typeof(LaserAssistGas), ag)) uiSettings.LaserAssistGas = (LaserAssistGas)ag;
                    double dynF = GetDouble(payload, "dynamicsFactor", uiSettings.CuttingDynamicsFactor);
                    if (dynF >= 1.0) uiSettings.CuttingDynamicsFactor = Math.Clamp(dynF, 1.0, 3.0);

                    if (payload.TryGetProperty("presets", out var presetsEl) && presetsEl.ValueKind == JsonValueKind.Array)
                    {
                        var list = new List<SheetPreset>();
                        foreach (var pr in presetsEl.EnumerateArray())
                        {
                            string pn = GetStr(pr, "name", "").Trim();
                            double pw = GetDouble(pr, "width", 0), ph = GetDouble(pr, "height", 0);
                            if (!string.IsNullOrWhiteSpace(pn) && pw >= 100 && pw <= 10000 && ph >= 100 && ph <= 10000)
                                list.Add(new SheetPreset(pn, pw, ph));
                        }
                        if (list.Count > 0) uiSettings.SheetPresets = list;
                    }

                    uiSettings.Save();
                    if (!wasAutoGap && uiSettings.AutoGapMarginByThickness)
                    {
                        if (TryApplyAutoGapMargin(force: true, out _))
                            OnSheetOptionsChanged();
                    }
                    preview.ColorByPart = uiSettings.ColorByPart;
                    if (colorBtn != null) colorBtn.Checked = uiSettings.ColorByPart;
                    RefreshPresetSelector();
                    SendWebTheme(force: true);
                    _ = SyncIpcStateAsync();
                    SendWebState();
                    if (wasShowRemnants && !uiSettings.ShowRemnants)
                    {
                        SendWebToast(AppLoc.T(
                            "Показ деловых кусков отключён — они не будут сохраняться в .lxds и .dxf.",
                            "Usable remnants hidden — they will not be saved to .lxds and .dxf."), "warn");
                    }
                    return;
                }

                case "toggleGrid":
                {
                    uiSettings.ShowGrid = GetBool(payload, "showGrid", !uiSettings.ShowGrid);
                    if (payload.TryGetProperty("snapToGrid", out var stg))
                        uiSettings.SnapToGrid = stg.ValueKind == JsonValueKind.True;
                    uiSettings.Save();
                    SendWebState();
                    return;
                }

                case "toggleRemnantsFlag":
                {
                    string flag = GetStr(payload, "flag", "show");
                    if (flag == "export")
                    {
                        uiSettings.CutRemnants = !uiSettings.CutRemnants;
                        if (!uiSettings.ShowRemnants)
                        {
                            SendWebToast(
                                uiSettings.CutRemnants
                                    ? AppLoc.T("Настройка экспорта деловых кусков включена, но пока отключён их показ, они не сохраняются в .lxds и .dxf.", "Remnant export flag enabled, but while remnant display is hidden they are not saved to .lxds or .dxf.")
                                    : AppLoc.T("Экспорт деловых кусков в .lxds и .dxf отключён.", "Remnant export to .lxds and .dxf disabled."),
                                "warn");
                        }
                        else
                        {
                            SendWebToast(uiSettings.CutRemnants
                                ? AppLoc.T("Экспорт деловых кусков в .lxds и .dxf включён.", "Remnant export to .lxds and .dxf enabled.")
                                : AppLoc.T("Экспорт деловых кусков в .lxds и .dxf отключён.", "Remnant export to .lxds and .dxf disabled."));
                        }
                    }
                    else
                    {
                        uiSettings.ShowRemnants = !uiSettings.ShowRemnants;
                        if (!uiSettings.ShowRemnants)
                        {
                            SendWebToast(
                                AppLoc.T("Показ деловых кусков отключён — они не будут сохраняться в .lxds и .dxf.", "Usable remnants hidden — they will not be saved to .lxds and .dxf."),
                                "warn");
                        }
                        else
                        {
                            SendWebToast(uiSettings.CutRemnants
                                ? AppLoc.T("Показ деловых кусков включён (сохраняются в .lxds и .dxf).", "Usable remnants shown (included in .lxds and .dxf).")
                                : AppLoc.T("Показ деловых кусков на листе включён (экспорт в .lxds и .dxf отключён).", "Usable remnants shown on sheet (export to .lxds and .dxf is disabled)."));
                        }
                    }
                    uiSettings.Save();
                    SendWebState();
                    return;
                }

                case "combineSelected":
                {
                    if (!EnsureLicenseUnlocked()) return;
                    if (preview.CombineSelectedPlacements(out string msg))
                    {
                        SendWebToast(msg);
                        SendWebState();
                    }
                    else SendWebToast(msg);
                    return;
                }

                case "coedgeSelected":
                {
                    if (!EnsureLicenseUnlocked()) return;
                    if (preview.CoedgeSelectedPlacements(uiSettings.CamOuterKerfMm, out string msg))
                    {
                        uiSettings.CamShowOverlay = true;
                        uiSettings.Save();
                        SendWebToast(msg);
                        SendWebState();
                    }
                    else SendWebToast(msg);
                    return;
                }

                case "ungroupSelected":
                {
                    if (preview.UngroupSelectedPlacements(out string msg))
                    {
                        SendWebToast(msg);
                        SendWebState();
                    }
                    else SendWebToast(msg);
                    return;
                }

                case "replicatePair":
                    if (!EnsureLicenseUnlocked()) return;
                    await ReplicateSelectedPairAsync();
                    return;

                case "sortCutOrder":
                {
                    string modeStr = GetStr(payload, "mode", uiSettings.CamSortMode.ToString());
                    if (!Enum.TryParse<CamCutSortMode>(modeStr, true, out var sortMode))
                        sortMode = CamCutSortMode.SmartNestedFirst;
                    uiSettings.CamSortMode = sortMode;
                    uiSettings.CamShowOverlay = true;
                    uiSettings.Save();
                    if (preview.SortSheetCutOrder(sortMode, out string msg))
                    {
                        SendWebToast(msg);
                        SendWebState();
                    }
                    else
                    {
                        SendWebToast(msg);
                        SendWebState();
                    }
                    return;
                }

                case "moveCutOrder":
                {
                    bool toFirst = GetBool(payload, "toFirst", true);
                    uiSettings.CamShowOverlay = true;
                    uiSettings.Save();
                    if (preview.MoveSelectedInCutOrder(toFirst, out string msg))
                    {
                        SendWebToast(msg);
                        SendWebState();
                    }
                    else SendWebToast(msg);
                    return;
                }

                case "toggleCamFlag":
                {
                    string flag = GetStr(payload, "flag", "");
                    if (flag == "overlay") uiSettings.CamShowOverlay = !uiSettings.CamShowOverlay;
                    else if (flag == "lead") { uiSettings.CamEnableLead = !uiSettings.CamEnableLead; if (uiSettings.CamEnableLead) uiSettings.CamShowOverlay = true; }
                    else if (flag == "kerf") uiSettings.CamEnableKerf = !uiSettings.CamEnableKerf;
                    else if (flag == "microjoint") { uiSettings.CamEnableMicrojoints = !uiSettings.CamEnableMicrojoints; if (uiSettings.CamEnableMicrojoints) uiSettings.CamShowOverlay = true; }
                    uiSettings.Save();
                    SendWebState();
                    return;
                }

                case "saveCamSettings":
                {
                    uiSettings.CamShowOverlay = GetBool(payload, "showOverlay", uiSettings.CamShowOverlay);
                    uiSettings.CamEnableKerf = GetBool(payload, "enableKerf", uiSettings.CamEnableKerf);
                    uiSettings.CamOuterKerfMm = Math.Clamp(GetDouble(payload, "outerKerfMm", uiSettings.CamOuterKerfMm), 0, 5);
                    uiSettings.CamInnerKerfMm = Math.Clamp(GetDouble(payload, "innerKerfMm", uiSettings.CamInnerKerfMm), 0, 5);
                    uiSettings.CamEnableLead = GetBool(payload, "enableLead", uiSettings.CamEnableLead);
                    if (Enum.TryParse<CamLeadStyle>(GetStr(payload, "leadStyle", uiSettings.CamLeadStyle.ToString()), true, out var lStyle))
                        uiSettings.CamLeadStyle = lStyle;
                    uiSettings.CamLeadLengthMm = Math.Clamp(GetDouble(payload, "leadLengthMm", uiSettings.CamLeadLengthMm), 0.2, 50);
                    uiSettings.CamLeadAngleDeg = Math.Clamp(GetDouble(payload, "leadAngleDeg", uiSettings.CamLeadAngleDeg), 10, 90);
                    uiSettings.CamCircleLeadAngleDeg = Math.Clamp(GetDouble(payload, "circleLeadAngleDeg", uiSettings.CamCircleLeadAngleDeg), 10, 90);
                    uiSettings.CamLeadArcRadiusMm = Math.Clamp(GetDouble(payload, "leadArcRadiusMm", uiSettings.CamLeadArcRadiusMm), 0, 25);
                    uiSettings.CamLeadOutLengthMm = Math.Clamp(GetDouble(payload, "leadOutLengthMm", uiSettings.CamLeadOutLengthMm), 0, 50);
                    uiSettings.CamOvercutMm = Math.Clamp(GetDouble(payload, "overcutMm", uiSettings.CamOvercutMm), 0, 10);
                    uiSettings.CamEnableMicrojoints = GetBool(payload, "enableMicrojoints", uiSettings.CamEnableMicrojoints);
                    uiSettings.CamMicrojointSizeMm = Math.Clamp(GetDouble(payload, "microjointSizeMm", uiSettings.CamMicrojointSizeMm), 0.2, 20);
                    uiSettings.CamMicrojointsPerContour = Math.Clamp(GetInt(payload, "microjointsPerContour", uiSettings.CamMicrojointsPerContour), 0, 32);
                    uiSettings.CamMicrojointSpacingMm = Math.Clamp(GetDouble(payload, "microjointSpacingMm", uiSettings.CamMicrojointSpacingMm), 0, 5000);
                    uiSettings.CamMicrojointMaxPartSizeMm = Math.Clamp(GetDouble(payload, "microjointMaxPartSizeMm", uiSettings.CamMicrojointMaxPartSizeMm), 0, 10000);
                    uiSettings.CamExportBlocks = GetBool(payload, "exportBlocks", uiSettings.CamExportBlocks);
                    uiSettings.CamMicrojointLeadIn = GetBool(payload, "microjointLeadIn", uiSettings.CamMicrojointLeadIn);
                    uiSettings.Save();
                    SendWebToast(AppLoc.T("Параметры технологии резки (CAM) сохранены.", "Laser cutting (CAM) settings saved."));
                    SendWebState();
                    return;
                }

                case "toggleMicrojointAt":
                {
                    if (!EnsureLicenseUnlocked()) return;
                    double wx = GetDouble(payload, "wx", 0);
                    double wy = GetDouble(payload, "wy", 0);
                    double tol = Math.Max(1.0, GetDouble(payload, "tol", 8));
                    if (preview.ToggleCustomMicrojointAt(wx, wy, tol, uiSettings.CamMicrojointSizeMm, out string msg, uiSettings.CamMicrojointLeadIn))
                    {
                        uiSettings.CamShowOverlay = true;
                        uiSettings.Save();
                        SendWebToast(msg);
                        SendWebState();
                    }
                    else SendWebToast(msg);
                    return;
                }

                case "setContoursType":
                {
                    string mode = GetStr(payload, "mode", "flip");
                    bool applyAllCopies = GetBool(payload, "applyAllCopies", false);
                    var items = new List<(int PlacementIndex, int ContourIndex)>();
                    if (payload.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in itemsEl.EnumerateArray())
                        {
                            int pi = GetInt(item, "pi", -1);
                            int ci = GetInt(item, "ci", -1);
                            if (pi >= 0 && ci >= 0) items.Add((pi, ci));
                        }
                    }
                    if (preview.SetContoursType(items, mode, applyAllCopies, uiSettings.ToLaserCamOptions(), out string msg))
                    {
                        uiSettings.CamShowOverlay = true;
                        uiSettings.Save();
                        UpdateView();
                        SendWebToast(msg);
                    }
                    else
                    {
                        SendWebToast(msg);
                    }
                    return;
                }

                case "setPartQty":
                {
                    int pi = GetInt(payload, "partIndex", -1);
                    int qty = Math.Clamp(GetInt(payload, "qty", 1), 1, 10000);
                    if (pi >= 0 && pi < parts.Count && parts[pi].Quantity != qty)
                    {
                        ClearKitAppliedState();
                        parts[pi] = parts[pi] with { Quantity = qty };
                        session.ClearLayout("quantity", AppLoc.T($"Количество «{parts[pi].Name}»: {qty}", $"Quantity \"{parts[pi].Name}\": {qty}"));
                        preview.ClearHistory();
                        UpdateList();
                        UpdateView();
                    }
                    return;
                }

                case "setPartThickness":
                {
                    int pi = GetInt(payload, "partIndex", -1);
                    double thk = Math.Round(Math.Clamp(GetDouble(payload, "thicknessMm", 0), 0, 500), 3);
                    if (pi >= 0 && pi < parts.Count && Math.Abs(parts[pi].ThicknessMm - thk) > 1e-4)
                    {
                        var oldPart = parts[pi];
                        var updatedPart = oldPart with { ThicknessMm = thk };
                        parts[pi] = updatedPart;
                        CarryKitBaseOnReplace(oldPart, updatedPart);
                        if (result != null)
                        {
                            foreach (var sh in result.Sheets)
                            {
                                for (int k = 0; k < sh.Placements.Count; k++)
                                {
                                    if (ReferenceEquals(sh.Placements[k].Part, oldPart))
                                        sh.Placements[k] = sh.Placements[k] with { Part = updatedPart };
                                }
                            }
                        }
                        UpdateList(pi);
                        if (TryApplyAutoGapMargin(force: false, out double autoThk))
                        {
                            SendWebToast(AppLoc.T(
                                $"Автоподбор ({autoThk:0.#} мм): зазор {(double)gap.Value:0.#} мм, отступ {(double)margin.Value:0.#} мм.",
                                $"Auto spacing ({autoThk:0.#} mm): gap {(double)gap.Value:0.#} mm, margin {(double)margin.Value:0.#} mm."));
                        }
                        UpdateView();
                    }
                    return;
                }

                case "setSheetThickness":
                {
                    int si = GetInt(payload, "sheetIndex", -1);
                    double thk = Math.Round(Math.Clamp(GetDouble(payload, "thicknessMm", 0), 0, 500), 3);
                    var r = session.SetSheetThickness(si, thk);
                    if (!r.Ok && !string.IsNullOrEmpty(r.Reason))
                        SendWebToast(r.Reason);
                    else if (TryApplyAutoGapMargin(force: false, out double autoThk))
                    {
                        SendWebToast(AppLoc.T(
                            $"Автоподбор ({autoThk:0.#} мм): зазор {(double)gap.Value:0.#} мм, отступ {(double)margin.Value:0.#} мм.",
                            $"Auto spacing ({autoThk:0.#} mm): gap {(double)gap.Value:0.#} mm, margin {(double)margin.Value:0.#} mm."));
                    }
                    UpdateView();
                    return;
                }

                case "setPartMirror":
                {
                    int pi = GetInt(payload, "partIndex", -1);
                    bool allow = GetBool(payload, "allow", false);
                    SetPartMirrorPermission(pi, allow);
                    UpdateList(pi);
                    SendWebState();
                    return;
                }

                case "setAllPartMirror":
                {
                    bool allow = GetBool(payload, "allow", false);
                    SetAllMirrorPermissions(allow);
                    SendWebState();
                    return;
                }

                case "removePart":
                {
                    int pi = GetInt(payload, "partIndex", -1);
                    if (pi >= 0 && pi < parts.Count)
                    {
                        var removed = parts[pi];
                        string name = removed.Name;
                        parts.RemoveAt(pi);
                        layerMaps.RemoveAt(pi);
                        kitBaseQuantities.Remove(removed);
                        if (parts.Count == 0) ClearKitAppliedState();
                        session.ClearLayout("remove-part", AppLoc.T($"Удалена деталь «{name}»", $"Removed part \"{name}\""));
                        preview.ClearHistory();
                        UpdateList();
                        UpdateView();
                    }
                    return;
                }

                case "highlightPart":
                {
                    int pi = GetInt(payload, "partIndex", -1);
                    bool zoom = GetBool(payload, "zoom", true);
                    if (pi >= 0 && pi < parts.Count && result != null)
                    {
                        syncingGrid = true;
                        try
                        {
                            if (pi < partsGrid.RowCount)
                            {
                                partsGrid.ClearSelection();
                                partsGrid.Rows[pi].Selected = true;
                            }
                        }
                        finally { syncingGrid = false; }
                        HighlightSelectedPartOnSheets(zoomToFit: zoom);
                        pendingFitSelection = zoom;
                        SendWebState();
                    }
                    return;
                }

                case "saveStockGroup":
                {
                    string key = GetStr(payload, "key", "").Trim();
                    if (!string.IsNullOrEmpty(key) && stockGroupConfigs.TryGetValue(key, out var cfg))
                    {
                        double prevW = cfg.WidthMm, prevH = cfg.HeightMm, prevG = cfg.GapMm, prevM = cfg.MarginMm;
                        cfg.WidthMm = Math.Clamp(GetDouble(payload, "width", cfg.WidthMm), 100, 10000);
                        cfg.HeightMm = Math.Clamp(GetDouble(payload, "height", cfg.HeightMm), 100, 10000);
                        cfg.GapMm = Math.Clamp(GetDouble(payload, "gap", cfg.GapMm), 0, 500);
                        cfg.MarginMm = Math.Clamp(GetDouble(payload, "margin", cfg.MarginMm), 0, 500);
                        cfg.AutoGapMargin = GetBool(payload, "autoGapMargin", cfg.AutoGapMargin);
                        int rot = GetInt(payload, "rotationStep", cfg.RotationStepDeg);
                        cfg.RotationStepDeg = rot is 90 or 45 or 30 or 15 or 1 ? rot : 90;
                        if (Enum.TryParse<PackingCornerPreference>(GetStr(payload, "corner", cfg.Corner.ToString()), true, out var cPref))
                            cfg.Corner = cPref;

                        bool dimsChanged = Math.Abs(cfg.WidthMm - prevW) > 1e-4 || Math.Abs(cfg.HeightMm - prevH) > 1e-4 ||
                                           Math.Abs(cfg.GapMm - prevG) > 1e-4 || Math.Abs(cfg.MarginMm - prevM) > 1e-4;
                        bool pureSwap = Math.Abs(cfg.WidthMm - prevH) <= 0.01 && Math.Abs(cfg.HeightMm - prevW) <= 0.01 &&
                                        Math.Abs(cfg.WidthMm - prevW) > 0.01 &&
                                        Math.Abs(cfg.GapMm - prevG) <= 1e-4 && Math.Abs(cfg.MarginMm - prevM) <= 1e-4;
                        if (stockGroupConfigs.Count == 1)
                        {
                            syncingSheetControls = true;
                            try
                            {
                                width.Value = (decimal)cfg.WidthMm;
                                height.Value = (decimal)cfg.HeightMm;
                                gap.Value = (decimal)cfg.GapMm;
                                margin.Value = (decimal)cfg.MarginMm;
                                manualGapMarginOverride = !cfg.AutoGapMargin;
                                SyncPresetSelectionToCurrentSize();
                            }
                            finally { syncingSheetControls = false; }
                        }
                        if (pureSwap && result != null && result.Sheets.Count > 0)
                        {
                            if (preview.RotateGroupSheets90(cfg.Material, cfg.ThicknessMm, clockwise: true))
                                pendingFitSheet = true;
                        }
                        else if (dimsChanged && result != null)
                        {
                            session.ClearLayout("stock-options", AppLoc.T($"Изменены параметры заготовки {cfg.Material} {cfg.ThicknessMm:0.#} мм", $"Stock options changed for {cfg.Material} {cfg.ThicknessMm:0.#} mm"));
                            preview.ClearHistory();
                            UpdateView();
                        }
                        SendWebToast(AppLoc.T(
                            $"Заготовка {cfg.Material} · {cfg.ThicknessMm:0.#} мм: {cfg.WidthMm:0}×{cfg.HeightMm:0}, зазор {cfg.GapMm:0.#}, отступ {cfg.MarginMm:0.#} мм.",
                            $"Stock {cfg.Material} · {cfg.ThicknessMm:0.#} mm: {cfg.WidthMm:0}×{cfg.HeightMm:0}, gap {cfg.GapMm:0.#}, margin {cfg.MarginMm:0.#} mm."));
                        SendWebState();
                    }
                    return;
                }

                case "resolvePartsMetadata":
                {
                    if (payload.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                    {
                        var refMap = new Dictionary<PartDefinition, PartDefinition>(ReferenceEqualityComparer.Instance);
                        int updatedCount = 0;
                        foreach (var item in itemsEl.EnumerateArray())
                        {
                            int pi = GetInt(item, "partIndex", -1);
                            string mat = GetStr(item, "material", "").Trim();
                            double thk = Math.Round(Math.Clamp(GetDouble(item, "thicknessMm", 0), 0, 500), 3);
                            if (pi < 0 || pi >= parts.Count) continue;
                            var oldPart = parts[pi];
                            string nextMat = !string.IsNullOrEmpty(mat) ? mat : oldPart.Material;
                            double nextThk = thk > 0 ? thk : oldPart.ThicknessMm;
                            if (string.Equals(nextMat, oldPart.Material, StringComparison.Ordinal) && Math.Abs(nextThk - oldPart.ThicknessMm) < 1e-4)
                                continue;
                            var nextPart = oldPart with { Material = nextMat, ThicknessMm = nextThk };
                            parts[pi] = nextPart;
                            refMap[oldPart] = nextPart;
                            CarryKitBaseOnReplace(oldPart, nextPart);
                            defaultMaterialParts.Remove(nextPart);
                            updatedCount++;
                        }
                        if (refMap.Count > 0 && result != null)
                        {
                            foreach (var sh in result.Sheets)
                            {
                                for (int k = 0; k < sh.Placements.Count; k++)
                                {
                                    var pl = sh.Placements[k];
                                    if (refMap.TryGetValue(pl.Part, out var np))
                                        sh.Placements[k] = pl with { Part = np };
                                }
                            }
                        }
                        if (updatedCount > 0)
                        {
                            SyncStockConfigsFromParts();
                            TryApplyAutoGapMargin(force: false, out _);
                            UpdateList();
                            UpdateView();
                            SendWebToast(AppLoc.T($"Обновлены параметры деталей: {updatedCount}.", $"Updated metadata for {updatedCount} part(s)."));
                        }
                    }
                    SendWebState();
                    return;
                }

                case "selectSheet":
                {
                    SelectSheetFromThumbnail(GetInt(payload, "sheet", 0));
                    if (uiSettings.AutoGapMarginByThickness && !manualGapMarginOverride)
                        TryApplyAutoGapMargin(force: false, out _);
                    pendingFitSheet = true;
                    SendWebState();
                    return;
                }

                case "createSheet":
                    if (result != null) preview.CreateSheet();
                    pendingFitSheet = true;
                    SendWebState();
                    return;

                case "deleteSheet":
                    DeleteSheetFromSidebar(GetInt(payload, "sheet", currentSheet), skipConfirm: true);
                    pendingFitSheet = true;
                    SendWebState();
                    return;

                case "exportSingleSheet":
                    if (!EnsureLicenseUnlocked()) return;
                    ExportSingleSheet(GetInt(payload, "sheet", currentSheet));
                    SendWebState();
                    return;

                case "exportSingleSheetNsp":
                    if (!EnsureLicenseUnlocked()) return;
                    ExportSingleSheetNsp(GetInt(payload, "sheet", currentSheet));
                    SendWebState();
                    return;

                case "exportSingleSheetPwj5":
                    if (!EnsureLicenseUnlocked()) return;
                    ExportSingleSheetPwj5(GetInt(payload, "sheet", currentSheet));
                    SendWebState();
                    return;

                case "selectIndices":
                {
                    if (result == null) return;
                    var list = new List<int>();
                    if (payload.TryGetProperty("indices", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var it in arr.EnumerateArray()) list.Add(it.GetInt32());
                    int actIdx = GetInt(payload, "activeIndex", list.Count > 0 ? list[^1] : -1);
                    preview.ResetSelection();
                    if (list.Count > 0)
                    {
                        foreach (int idx in list)
                            preview.ApplyWorldClickSelection(idx, additive: true);
                        if (actIdx >= 0) preview.ApplyWorldClickSelection(actIdx, additive: false);
                        if (list.Count > 1)
                        {
                            preview.ResetSelection();
                            foreach (int idx in list)
                                preview.ApplyWorldClickSelection(idx, additive: true);
                        }
                        preview.ExpandSelectionToCombinedGroups();
                    }
                    SendWebState();
                    return;
                }

                case "canvasClick":
                {
                    double wx = GetDouble(payload, "wx"), wy = GetDouble(payload, "wy");
                    double tol = GetDouble(payload, "tol", 1.0);
                    bool add = GetBool(payload, "additive", false);
                    int hit = preview.HitTestWorld(wx, wy, tol);
                    preview.ApplyWorldClickSelection(hit, add);
                    SendWebState();
                    return;
                }

                case "selectBox":
                {
                    preview.SelectWorldBox(
                        GetDouble(payload, "x1"), GetDouble(payload, "y1"),
                        GetDouble(payload, "x2"), GetDouble(payload, "y2"),
                        GetBool(payload, "windowFull", true), GetBool(payload, "additive", false));
                    SendWebState();
                    return;
                }

                case "previewDrag":
                {
                    bool valid = preview.ValidateWorldDragOffset(GetDouble(payload, "dx"), GetDouble(payload, "dy"));
                    PostWebObject(new { type = "dragPreview", valid });
                    return;
                }

                case "commitDrag":
                    preview.CommitWorldDrag(GetDouble(payload, "dx"), GetDouble(payload, "dy"));
                    SendWebState();
                    return;

                case "moveDelta":
                    preview.MoveSelected(GetDouble(payload, "dx"), GetDouble(payload, "dy"));
                    SendWebState();
                    return;

                case "rotate":
                    preview.RotateSelected(GetDouble(payload, "deg"), GetBool(payload, "individually", false));
                    SendWebState();
                    return;

                case "rotateAround":
                    preview.RotateSelectedAround(GetDouble(payload, "deg"), GetDouble(payload, "pivotX"), GetDouble(payload, "pivotY"));
                    SendWebState();
                    return;

                case "mirror":
                    manualMirrorCheck.Checked = true;
                    preview.MirrorSelected();
                    SendWebState();
                    return;

                case "align":
                    if (Enum.TryParse<LayoutAlignment>(GetStr(payload, "mode", "Left"), true, out var alignMode))
                        preview.AlignSelected(alignMode);
                    SendWebState();
                    return;

                case "distribute":
                    if (Enum.TryParse<LayoutDistribution>(GetStr(payload, "axis", "Horizontal"), true, out var distAxis))
                        preview.DistributeSelected(distAxis);
                    SendWebState();
                    return;

                case "transferToSheet":
                    preview.TransferSelectionToSheet(GetInt(payload, "targetSheet", 0));
                    SendWebState();
                    return;

                case "transferToNewSheet":
                    preview.TransferSelectionToNewSheet();
                    pendingFitSheet = true;
                    SendWebState();
                    return;

                case "copy":
                    preview.CopySelection();
                    SendWebState();
                    return;

                case "cut":
                    preview.CutSelection();
                    SendWebState();
                    return;

                case "paste":
                    preview.PasteSelection();
                    SendWebState();
                    return;

                case "selectAll":
                    preview.SelectAll();
                    SendWebState();
                    return;

                case "undo":
                    preview.Undo();
                    UpdateList();
                    SendWebState();
                    return;

                case "placePartFromList":
                {
                    int partIdx = GetInt(payload, "partIndex", -1);
                    if (partIdx < 0 || partIdx >= parts.Count) return;
                    EnsureEditableLayout();
                    double wx = GetDouble(payload, "wx", 0);
                    double wy = GetDouble(payload, "wy", 0);
                    bool center = GetBool(payload, "center", true);
                    if (preview.PlacePartFromList(partIdx, wx, wy, center, out bool qtyInc))
                    {
                        UpdateList(partIdx);
                        if (qtyInc)
                            SendWebToast(AppLoc.T($"Размещена деталь «{parts[partIdx].Name}» (количество увеличено до {parts[partIdx].Quantity} шт.).", $"Placed \"{parts[partIdx].Name}\" (quantity increased to {parts[partIdx].Quantity})."));
                        else
                            SendWebToast(AppLoc.T($"Деталь «{parts[partIdx].Name}» размещена на листе.", $"Placed \"{parts[partIdx].Name}\" on sheet."));
                    }
                    SendWebState();
                    return;
                }

                case "addGraphic":
                {
                    if (!Enum.TryParse<GraphicShapeKind>(GetStr(payload, "kind", "Rectangle"), true, out var gKind))
                        return;
                    EnsureEditableLayout();
                    string gLayer = GetStr(payload, "layer", "CUT").Equals("ENGRAVE", StringComparison.OrdinalIgnoreCase)
                        ? "ENGRAVE" : "CUT";
                    var gItem = new SheetGraphicItem(
                        Guid.NewGuid(), gLayer, gKind,
                        GetDouble(payload, "x1"), GetDouble(payload, "y1"),
                        GetDouble(payload, "x2"), GetDouble(payload, "y2"),
                        GetStr(payload, "text", ""),
                        Math.Max(0, GetDouble(payload, "cornerRadius", 0)),
                        GetDouble(payload, "arcSweep", 0));
                    preview.AddGraphic(gItem);
                    SendWebState();
                    PostWebObject(new { type = "graphicSelected", id = gItem.Id.ToString("D") });
                    return;
                }

                case "explodeTarget":
                {
                    if (Guid.TryParse(GetStr(payload, "graphicId", ""), out var gid))
                    {
                        int n = preview.ExplodeGraphic(gid);
                        SendWebToast(n > 0 ? AppLoc.T($"Фигура разбита на примитивы ({n}).", $"Shape exploded into {n} entities.") : AppLoc.T("Выберите прямоугольник или текст для разбиения.", "Select a rectangle or text to explode."));
                        SendWebState();
                        return;
                    }
                    int count = preview.ExplodeSelectedPlacement();
                    if (count > 0)
                    {
                        UpdateList();
                        SendWebToast(AppLoc.T($"Контур детали разбит на {count} примитивов графики листа.", $"Part contour exploded into {count} sheet graphic entities."));
                    }
                    else
                    {
                        SendWebToast(AppLoc.T("Выберите прямоугольник, текст или деталь для разбиения.", "Select a rectangle, text, or part to explode."));
                    }
                    SendWebState();
                    return;
                }

                case "scaleTarget":
                {
                    double sx = GetDouble(payload, "scaleX", 1);
                    double sy = GetDouble(payload, "scaleY", sx);
                    double? bx = payload.TryGetProperty("baseX", out var bxEl) && bxEl.ValueKind == JsonValueKind.Number ? bxEl.GetDouble() : null;
                    double? by = payload.TryGetProperty("baseY", out var byEl) && byEl.ValueKind == JsonValueKind.Number ? byEl.GetDouble() : null;
                    if (sx <= 1e-3 || sy <= 1e-3) { SendWebToast(AppLoc.T("Масштаб должен быть больше 0.", "Scale must be greater than 0.")); return; }

                    if (Guid.TryParse(GetStr(payload, "graphicId", ""), out var gid))
                    {
                        bool ok = preview.ScaleGraphic(gid, sx, sy, bx, by);
                        if (ok) SendWebToast(AppLoc.T($"Фигура масштабирована ({sx:0.###}×{sy:0.###}).", $"Shape scaled ({sx:0.###}×{sy:0.###})."));
                        SendWebState();
                        return;
                    }
                    if (preview.ScaleSelectedPlacement(sx, sy, out string msg, bx, by))
                    {
                        UpdateList();
                        SendWebToast(msg);
                    }
                    else
                    {
                        SendWebToast(msg);
                    }
                    SendWebState();
                    return;
                }

                case "trimAt":
                {
                    double wx = GetDouble(payload, "wx", 0);
                    double wy = GetDouble(payload, "wy", 0);
                    double tol = Math.Max(0.5, GetDouble(payload, "tol", 8));
                    CadGeometryOps.SceneTarget? explicitTarget = TryReadSceneTarget(payload);
                    if (preview.TrimAt(wx, wy, tol, out string msg, out Guid? nextGraphicId, explicitTarget))
                    {
                        UpdateList();
                        SendWebToast(msg);
                        SendWebState();
                        if (nextGraphicId.HasValue)
                            PostWebObject(new { type = "graphicSelected", id = nextGraphicId.Value.ToString("D") });
                    }
                    else
                    {
                        SendWebToast(msg);
                    }
                    return;
                }

                case "extendAt":
                {
                    double wx = GetDouble(payload, "wx", 0);
                    double wy = GetDouble(payload, "wy", 0);
                    double tol = Math.Max(0.5, GetDouble(payload, "tol", 8));
                    CadGeometryOps.SceneTarget? explicitTarget = TryReadSceneTarget(payload);
                    if (preview.ExtendAt(wx, wy, tol, out string msg, explicitTarget))
                    {
                        UpdateList();
                        SendWebToast(msg);
                        SendWebState();
                    }
                    else
                    {
                        SendWebToast(msg);
                    }
                    return;
                }

                case "splitAt":
                {
                    double wx = GetDouble(payload, "wx", 0);
                    double wy = GetDouble(payload, "wy", 0);
                    double tol = Math.Max(0.5, GetDouble(payload, "tol", 8));
                    Guid? explicitGid = Guid.TryParse(GetStr(payload, "graphicId", ""), out var parsedGid) ? parsedGid : null;
                    if (preview.SplitPlacementByLineAt(wx, wy, tol, out string msg, explicitGid))
                    {
                        UpdateList();
                        SendWebToast(msg);
                        SendWebState();
                        PostWebObject(new { type = "setDrawTool", tool = "select" });
                    }
                    else
                    {
                        SendWebToast(msg);
                    }
                    return;
                }

                case "moveGraphic":
                {
                    if (Guid.TryParse(GetStr(payload, "id", ""), out var gid))
                    {
                        preview.MoveGraphic(gid, GetDouble(payload, "dx"), GetDouble(payload, "dy"));
                        SendWebState();
                    }
                    return;
                }

                case "removeGraphic":
                {
                    if (Guid.TryParse(GetStr(payload, "id", ""), out var gid))
                    {
                        preview.RemoveGraphic(gid);
                        SendWebState();
                    }
                    return;
                }

                case "clearGraphics":
                {
                    int removed = preview.ClearSheetGraphics();
                    if (removed > 0) SendWebToast(AppLoc.T($"Удалено графических объектов: {removed}", $"Removed {removed} graphic object(s)"));
                    SendWebState();
                    return;
                }

                case "createParametricShape":
                {
                    try
                    {
                        string mode = GetStr(payload, "mode", "rect");
                        string target = GetStr(payload, "target", "sheet");
                        string layer = GetStr(payload, "layer", "CUT").Equals("ENGRAVE", StringComparison.OrdinalIgnoreCase) ? "ENGRAVE" : "CUT";
                        double px = GetDouble(payload, "x", currentOptionsSnapshotMargin());
                        double py = GetDouble(payload, "y", currentOptionsSnapshotMargin());
                        int qty = Math.Clamp(GetInt(payload, "qty", 1), 1, 10000);
                        string customName = GetStr(payload, "name", "").Trim();

                        double currentOptionsSnapshotMargin() => (result?.Options ?? CurrentOptions()).MarginMm;

                        if (target == "part")
                        {
                            PartDefinition createdPart = mode switch
                            {
                                "disc" => SheetGraphicGeometry.BuildParametricDiscPart(
                                    string.IsNullOrEmpty(customName) ? AppLoc.T($"Шайба D{GetDouble(payload, "outerD", 100):0}", $"Washer D{GetDouble(payload, "outerD", 100):0}") : customName,
                                    Math.Max(2, GetDouble(payload, "outerD", 100)),
                                    Math.Max(0, GetDouble(payload, "innerD", 0)),
                                    qty),
                                _ => SheetGraphicGeometry.BuildParametricRectanglePart(
                                    string.IsNullOrEmpty(customName) ? AppLoc.T($"Прямоуг. {GetDouble(payload, "w", 100):0}×{GetDouble(payload, "h", 60):0}", $"Rect {GetDouble(payload, "w", 100):0}×{GetDouble(payload, "h", 60):0}") : customName,
                                    Math.Max(1, GetDouble(payload, "w", 100)),
                                    Math.Max(1, GetDouble(payload, "h", 60)),
                                    Math.Max(0, GetDouble(payload, "cornerRadius", 0)),
                                    qty)
                            };
                            AddEmbeddedPart(createdPart, placeOnCurrentSheet: false);
                            SendWebToast(AppLoc.T($"Добавлена деталь «{createdPart.Name}» ({qty} шт.)", $"Added part \"{createdPart.Name}\" ({qty} pcs)"));
                        }
                        else
                        {
                            EnsureEditableLayout();
                            Guid? createdGraphicId = null;
                            if (mode == "disc")
                            {
                                double od = Math.Max(2, GetDouble(payload, "outerD", 100));
                                double id = Math.Max(0, GetDouble(payload, "innerD", 0));
                                double r = od * 0.5;
                                var outerCircleId = Guid.NewGuid();
                                createdGraphicId = outerCircleId;
                                preview.AddGraphic(new SheetGraphicItem(outerCircleId, layer, GraphicShapeKind.Circle, px + r, py + r, r, 0));
                                if (id > 0.2 && id < od - 0.5)
                                    preview.AddGraphic(new SheetGraphicItem(Guid.NewGuid(), layer, GraphicShapeKind.Circle, px + r, py + r, id * 0.5, 0));
                            }
                            else if (mode == "line")
                            {
                                double len = Math.Max(1, GetDouble(payload, "w", 100));
                                double ang = GetDouble(payload, "angle", 0) * Math.PI / 180.0;
                                var lineId = Guid.NewGuid();
                                createdGraphicId = lineId;
                                preview.AddGraphic(new SheetGraphicItem(lineId, layer, GraphicShapeKind.Line, px, py, px + len * Math.Cos(ang), py + len * Math.Sin(ang)));
                            }
                            else if (mode == "text")
                            {
                                string txt = GetStr(payload, "text", AppLoc.T("ТЕКСТ", "TEXT"));
                                double th = Math.Clamp(GetDouble(payload, "h", 10), 2, 200);
                                double ang = GetDouble(payload, "angle", 0);
                                var textId = Guid.NewGuid();
                                createdGraphicId = textId;
                                preview.AddGraphic(new SheetGraphicItem(textId, layer, GraphicShapeKind.Text, px, py, th, ang, txt));
                            }
                            else
                            {
                                var rectangleId = Guid.NewGuid();
                                createdGraphicId = rectangleId;
                                preview.AddGraphic(new SheetGraphicItem(
                                    rectangleId, layer, GraphicShapeKind.Rectangle,
                                    px, py, Math.Max(1, GetDouble(payload, "w", 100)), Math.Max(1, GetDouble(payload, "h", 60)),
                                    CornerRadius: Math.Max(0, GetDouble(payload, "cornerRadius", 0))));
                            }
                            SendWebState();
                            if (createdGraphicId.HasValue)
                                PostWebObject(new { type = "graphicSelected", id = createdGraphicId.Value.ToString("D") });
                        }
                    }
                    catch (Exception ex) { SendWebToast(AppLoc.T("Ошибка фигуры: ", "Shape error: ") + ex.Message); }
                    return;
                }

                case "createArray":
                {
                    if (!EnsureLicenseUnlocked()) return;
                    string target = GetStr(payload, "target", "placement");
                    bool circular = GetBool(payload, "circular", false);
                    int cols = GetInt(payload, "cols", 2);
                    int rows = GetInt(payload, "rows", 2);
                    double stepX = GetDouble(payload, "stepX", 10);
                    double stepY = GetDouble(payload, "stepY", 10);
                    bool useGap = GetBool(payload, "useGap", true);
                    double cx = GetDouble(payload, "cx", 500);
                    double cy = GetDouble(payload, "cy", 500);
                    int count = GetInt(payload, "count", 6);
                    double totalAngle = GetDouble(payload, "totalAngleDeg", 360);
                    bool rotateItems = GetBool(payload, "rotateItems", true);

                    int added = 0;
                    if (target == "graphic" && Guid.TryParse(GetStr(payload, "graphicId", ""), out var gid))
                    {
                        added = preview.ArrayGraphic(gid, circular, cols, rows, stepX, stepY, useGap, cx, cy, count, totalAngle);
                    }
                    else
                    {
                        added = preview.ArraySelectedPlacement(circular, cols, rows, stepX, stepY, useGap, cx, cy, count, totalAngle, rotateItems);
                        UpdateList();
                    }
                    SendWebToast(added > 0
                        ? AppLoc.T($"Создан массив (+{added} копий).", $"Array created (+{added} copies).")
                        : AppLoc.T("Выберите деталь или фигуру для создания массива.", "Select a part or shape to create an array."));
                    SendWebState();
                    return;
                }

                case "convertGraphicsToPart":
                {
                    if (!EnsureLicenseUnlocked()) return;
                    if (result == null || currentSheet < 0 || currentSheet >= result.Sheets.Count) return;
                    var sheet = result.Sheets[currentSheet];
                    var items = new List<SheetGraphicItem>();
                    if (Guid.TryParse(GetStr(payload, "graphicId", ""), out var onlyId))
                    {
                        var found = sheet.Graphics.FirstOrDefault(g => g.Id == onlyId);
                        if (found != null) items.Add(found);
                    }
                    else
                    {
                        items.AddRange(sheet.Graphics);
                    }
                    if (items.Count == 0) { SendWebToast(AppLoc.T("На листе нет графики для сборки детали.", "No sheet graphics to convert into a part.")); return; }
                    try
                    {
                        string partName = GetStr(payload, "name", AppLoc.T($"Деталь_{parts.Count + 1}", $"Part_{parts.Count + 1}"));
                        var rawEls = items.SelectMany(SheetGraphicGeometry.ToDxfElements).ToList();
                        var islands = CadGeometryOps.SplitDisconnectedIslands(rawEls);
                        if (islands.Count <= 1)
                        {
                            var built = SheetGraphicGeometry.BuildPartFromGraphics(partName, items, 1);
                            AddEmbeddedPart(built, placeOnCurrentSheet: false);
                            SendWebToast(AppLoc.T($"Контур собран в деталь «{built.Name}» и добавлен в список проекта.", $"Contour converted to part \"{built.Name}\" and added to project."));
                        }
                        else
                        {
                            int addedCount = 0;
                            for (int i = 0; i < islands.Count; i++)
                            {
                                var islandGraphics = islands[i].Select(el => CadGeometryOps.FromDxfToGraphic(el)).Where(g => g != null).Cast<SheetGraphicItem>().ToList();
                                if (islandGraphics.Count == 0) continue;
                                var built = SheetGraphicGeometry.BuildPartFromGraphics(AppLoc.T($"{partName} (ч. {i + 1})", $"{partName} (pt. {i + 1})"), islandGraphics, 1);
                                AddEmbeddedPart(built, placeOnCurrentSheet: false);
                                addedCount++;
                            }
                            SendWebToast(AppLoc.T($"Контуры собраны в отдельные детали: {addedCount} шт.", $"Contours converted to {addedCount} separate part(s)."));
                        }
                    }
                    catch (Exception ex)
                    {
                        SendWebToast(AppLoc.T("Не удалось собрать деталь: ", "Failed to build part: ") + ex.Message);
                    }
                    return;
                }

                case "applyProposal":
                    ApplyProposal();
                    pendingFitSheet = true;
                    SendWebState();
                    return;

                case "rejectProposal":
                    workspace.RejectPending(AppLoc.T("Оператор отклонил предложение.", "Operator rejected the proposal."));
                    SendWebState();
                    return;

                case "toggleProposalView":
                    ToggleProposalPreview();
                    return;

                case "layerModalResult":
                    HandleLayerModalResult(payload);
                    return;

                case "licenseLoadFile":
                {
                    using var dlg = new OpenFileDialog
                    {
                        Filter = AppLoc.T("Ключ лицензии (*.lic;*.key;*.txt)|*.lic;*.key;*.txt|Все файлы|*.*", "License Key (*.lic;*.key;*.txt)|*.lic;*.key;*.txt|All files|*.*"),
                        Title = AppLoc.T("Выберите файл ключа", "Select License Key File")
                    };
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        try
                        {
                            string keyText = File.ReadAllText(dlg.FileName).Trim();
                            PostWebObject(new { type = "licenseResult", ok = true, keyText, message = "", closeModal = false });
                        }
                        catch (Exception ex)
                        {
                            PostWebObject(new { type = "licenseResult", ok = false, message = AppLoc.T("Не удалось прочитать файл: ", "Failed to read file: ") + ex.Message });
                        }
                    }
                    return;
                }

                case "licenseStartTrial":
                {
                    string? err = await Task.Run(LicenseManager.StartTrialAsync);
                    SendWebState();
                    PostWebObject(new
                    {
                        type = "licenseResult",
                        ok = err == null,
                        message = err ?? LicenseManager.Describe(),
                        closeModal = err == null && LicenseManager.Unlocked
                    });
                    return;
                }

                case "licenseActivate":
                {
                    string key = GetStr(payload, "key", "");
                    string? err = await Task.Run(() => LicenseManager.ActivateAsync(key));
                    SendWebState();
                    PostWebObject(new
                    {
                        type = "licenseResult",
                        ok = err == null,
                        message = err ?? LicenseManager.Describe(),
                        closeModal = err == null && LicenseManager.Unlocked
                    });
                    return;
                }

                case "licenseRelease":
                {
                    string? err = await Task.Run(LicenseManager.ReleaseAsync);
                    SendWebState();
                    PostWebObject(new
                    {
                        type = "licenseResult",
                        ok = err == null,
                        message = err ?? AppLoc.T("Компьютер отвязан от лицензии.", "Computer released from license."),
                        closeModal = false
                    });
                    return;
                }

                case "openLicenseBuy":
                {
                    string buyUrl = AppLoc.IsEnglish ? "https://consysto.pro/en/nesting.html" : "https://consysto.pro/nesting.html";
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(buyUrl) { UseShellExecute = true });
                    return;
                }

                case "openHelp":
                    OpenHelpManual();
                    return;

                case "checkUpdates":
                {
                    bool interactive = GetBool(payload, "interactive", true);
                    var release = await AppUpdateService.CheckForUpdatesAsync();
                    SendWebState();
                    if (release == null)
                    {
                        if (interactive)
                            SendWebToast(AppLoc.T("Не удалось проверить обновления. Проверьте подключение к интернету.", "Could not check for updates. Check your internet connection."), "warn");
                        return;
                    }
                    if (release.Version > AppUpdateService.CurrentVersion)
                    {
                        if (interactive)
                        {
                            uiSettings.SkippedUpdateVersion = "";
                            uiSettings.Save();
                            SendWebState();
                            PostWebObject(new { type = "openUpdateModal" });
                        }
                    }
                    else if (interactive)
                    {
                        SendWebToast(AppLoc.T($"Установлена последняя версия ({AppUpdateService.CurrentVersionDisplay}).", $"You are up to date ({AppUpdateService.CurrentVersionDisplay})."));
                    }
                    return;
                }

                case "getUpdateNotes":
                {
                    var notes = await AppUpdateService.GetReleaseNotesAsync(AppLoc.IsEnglish);
                    var items = notes.Select(n => new { version = AppUpdateService.FormatVersion(n.Version), text = n.Text }).ToArray();
                    PostWebObject(new { type = "updateNotes", items });
                    return;
                }

                case "skipUpdateVersion":
                {
                    string ver = GetStr(payload, "version", "").Trim();
                    if (!string.IsNullOrEmpty(ver))
                    {
                        uiSettings.SkippedUpdateVersion = ver;
                        uiSettings.Save();
                        SendWebState();
                    }
                    return;
                }

                case "installUpdate":
                {
                    var release = AppUpdateService.LatestRelease;
                    if (release == null || release.Version <= AppUpdateService.CurrentVersion)
                    {
                        PostWebObject(new { type = "updateError", message = AppLoc.T("Нет доступного обновления.", "No update available.") });
                        return;
                    }
                    if (activeOptimization != null)
                    {
                        PostWebObject(new { type = "updateError", message = AppLoc.T("Дождитесь завершения раскроя перед обновлением.", "Wait for nesting optimization to finish before updating.") });
                        return;
                    }
                    if (!AppUpdateService.IsInstalledCopy || release.Installer == null)
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(release.Page.ToString()) { UseShellExecute = true });
                        return;
                    }
                    if (HasUnsavedChanges())
                    {
                        var ans = MessageBox.Show(
                            this,
                            AppLoc.T("В проекте есть несохранённые изменения. Продолжить обновление без сохранения?", "The project has unsaved changes. Continue updating without saving?"),
                            AppLoc.T("Обновление Consysto Nesting", "Consysto Nesting Update"),
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2);
                        if (ans != DialogResult.Yes)
                        {
                            PostWebObject(new { type = "updateError", message = "" });
                            return;
                        }
                    }

                    var (ok, setupPath, err) = await AppUpdateService.DownloadAndVerifyAsync(release, pct =>
                    {
                        if (!IsDisposed && webReady)
                            BeginInvoke(() => PostWebObject(new { type = "updateProgress", progress = pct }));
                    });
                    SendWebState();

                    if (!ok || string.IsNullOrEmpty(setupPath))
                    {
                        PostWebObject(new { type = "updateError", message = err ?? AppLoc.T("Не удалось скачать обновление.", "Failed to download update.") });
                        return;
                    }

                    if (!AppUpdateService.LaunchInstallerForUpdate(setupPath))
                    {
                        PostWebObject(new { type = "updateError", message = AppLoc.T("Не удалось запустить установщик.", "Failed to launch installer.") });
                        return;
                    }

                    MarkProjectClean();
                    Close();
                    Environment.Exit(0);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            SendWebToast(AppLoc.T("Ошибка: ", "Error: ") + ex.Message);
        }
    }

    internal static PartDefinition BuildPartForImport(
        DxfLayerInspection inspection,
        int quantity,
        IReadOnlyDictionary<string, LayerOperation> layerMap,
        double stitchToleranceMm,
        out bool usedInteriorOpenCuts,
        bool softImport = false)
    {
        return DxfLayerMapping.BuildAuto(inspection, quantity, layerMap, stitchToleranceMm, out usedInteriorOpenCuts, softImport);
    }

    private void HandleLayerModalResult(JsonElement payload)
    {
        string reqId = payload.TryGetProperty("requestId", out var rp) ? rp.GetString() ?? "" : "";
        if (!pendingLayerRequests.TryGetValue(reqId, out var pending)) return;

        bool applied = payload.TryGetProperty("applied", out var ap) && ap.ValueKind == JsonValueKind.True;
        if (!applied)
        {
            pendingLayerRequests.Remove(reqId);
            pending.Tcs.TrySetResult(null);
            return;
        }

        bool batch = payload.TryGetProperty("applyForBatch", out var bp) && bp.ValueKind == JsonValueKind.True;
        var map = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase);
        if (payload.TryGetProperty("assignments", out var assignEl) && assignEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in assignEl.EnumerateObject())
                map[prop.Name] = (LayerOperation)prop.Value.GetInt32();
        }

        var missing = map.Where(x => x.Value == LayerOperation.Unassigned).Select(x => x.Key).ToArray();
        if (missing.Length > 0)
        {
            PostWebObject(new { type = "layerModalError", message = AppLoc.T("Не назначены операции слоям: ", "Layers without an assigned operation: ") + string.Join(", ", missing) });
            return;
        }
        if (!map.Values.Contains(LayerOperation.Cut))
        {
            PostWebObject(new { type = "layerModalError", message = AppLoc.T("Нужен хотя бы один слой резки (CUT).", "At least one CUT layer is required.") });
            return;
        }

        try
        {
            BuildPartForImport(pending.Inspection, 1, map, uiSettings.ContourStitchToleranceMm, out _, uiSettings.SoftDxfImport || pending.Inspection.UsedSoftImport);
        }
        catch (Exception ex)
        {
            PostWebObject(new { type = "layerModalError", message = ex.Message });
            return;
        }

        PostWebObject(new { type = "layerModalAccepted" });
        pendingLayerRequests.Remove(reqId);
        pending.Tcs.TrySetResult((true, batch, map));
    }

    private Task<(bool Applied, bool ApplyForBatch, Dictionary<string, LayerOperation> Assignments)?> PromptLayersInWebViewAsync(
        DxfLayerInspection inspection,
        IReadOnlyDictionary<string, LayerOperation>? initial,
        bool isSingleFileEdit)
    {
        if (!webReady || webView == null)
        {
            using var form = new LayerMappingForm(inspection, initial, uiSettings.ContourStitchToleranceMm, uiSettings.SoftDxfImport || inspection.UsedSoftImport);
            if (form.ShowDialog(this) != DialogResult.OK)
                return Task.FromResult<(bool, bool, Dictionary<string, LayerOperation>)?>(null);
            return Task.FromResult<(bool, bool, Dictionary<string, LayerOperation>)?>(
                (true, form.ApplyForBatch, new Dictionary<string, LayerOperation>(form.Assignments, StringComparer.OrdinalIgnoreCase)));
        }

        string reqId = $"lm_{++layerRequestSeq}";
        var tcs = new TaskCompletionSource<(bool, bool, Dictionary<string, LayerOperation>)?>();
        pendingLayerRequests[reqId] = new PendingLayerRequest(inspection, tcs);
        var msg = webStateBuilder.BuildLayerInspectionPayload(reqId, inspection, initial, isSingleFileEdit);
        PostWebObject(msg);
        return tcs.Task;
    }

    private async Task ImportFilesInteractiveAsync(IEnumerable<string> paths)
    {
        var pathList = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        var errors = new List<string>();
        int added = 0, merged = 0;
        bool anyInteriorOpenCuts = false;
        bool anySoftNotes = false;
        Dictionary<string, LayerOperation>? sharedMappings = null;

        bool canFastParallelBatch = pathList.Count >= 3 &&
            pathList.All(p => Path.GetExtension(p).Equals(".dxf", StringComparison.OrdinalIgnoreCase)) &&
            uiSettings.MergeAllDxfLayersToCut;

        if (canFastParallelBatch)
        {
            bool soft = uiSettings.SoftDxfImport;
            double stitchTol = uiSettings.ContourStitchToleranceMm;
            var batch = new (PartDefinition? Part, Dictionary<string, LayerOperation>? Map, bool OpenSlits, bool SoftNotes, string? Error)[pathList.Count];
            int done = 0;
            SendWebToast(AppLoc.T($"Импорт и аудит DXF: 0 / {pathList.Count}...", $"Importing & auditing DXF: 0 / {pathList.Count}..."));

            await Task.Run(() =>
            {
                int dop = Math.Clamp(Environment.ProcessorCount - 1, 1, 6);
                Parallel.For(0, pathList.Count, new ParallelOptions { MaxDegreeOfParallelism = dop }, idx =>
                {
                    string file = pathList[idx];
                    try
                    {
                        var insp = DxfLayerMapping.Inspect(file, soft);
                        var lmap = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase);
                        foreach (var l in insp.Layers) lmap[l.Name] = LayerOperation.Cut;
                        var part = BuildPartForImport(insp, 1, lmap, stitchTol, out bool openSlits, soft);
                        if (uiSettings.AutoParseFileNames)
                            part = FileNameMetadataParser.ApplyTo(part, file, uiSettings.FileNameTemplates);
                        batch[idx] = (part, lmap, openSlits, part.SoftContours || insp.Notes.Count > 0, null);
                    }
                    catch (Exception ex)
                    {
                        batch[idx] = (null, null, false, false, Path.GetFileName(file) + ": " + ex.Message);
                    }
                    int curDone = Interlocked.Increment(ref done);
                    if (curDone % 8 == 0 || curDone == pathList.Count)
                    {
                        try
                        {
                            BeginInvoke(() =>
                            {
                                if (!IsDisposed) status.Text = AppLoc.T($"Импорт и аудит DXF: {curDone} / {pathList.Count}...", $"Importing & auditing DXF: {curDone} / {pathList.Count}...");
                            });
                        }
                        catch { }
                    }
                });
            });

            foreach (var item in batch)
            {
                if (item.Error != null) { errors.Add(item.Error); continue; }
                if (item.Part == null || item.Map == null) continue;
                if (item.OpenSlits) anyInteriorOpenCuts = true;
                if (item.SoftNotes) anySoftNotes = true;
                var builtPart = item.Part;
                int matchIdx = uiSettings.MergeIdenticalPartsOnImport ? FindIdenticalPartIndex(builtPart, uiSettings.DuplicateGeometryToleranceMm) : -1;
                if (matchIdx >= 0)
                {
                    ClearKitAppliedState();
                    parts[matchIdx] = parts[matchIdx] with { Quantity = parts[matchIdx].Quantity + builtPart.Quantity };
                    merged++;
                }
                else
                {
                    parts.Add(builtPart);
                    layerMaps.Add(item.Map);
                    if (lastAppliedKitCount > 0) kitBaseQuantities[builtPart] = builtPart.Quantity;
                    added++;
                }
            }
        }
        else
        {
        foreach (var file in pathList)
        {
            try
            {
                string importPath = file;
                string? importedMaterial = null;
                double importedThickness = 0;
                if (Path.GetExtension(file).Equals(".ipt", StringComparison.OrdinalIgnoreCase))
                {
                    SendWebToast(AppLoc.T($"Получаю развёртку Inventor: {Path.GetFileName(file)}...", $"Exporting Inventor flat pattern: {Path.GetFileName(file)}..."));
                    var exported = await InventorImportService.ExportFlatPatternAsync(file);
                    importPath = exported.DxfPath;
                    importedMaterial = exported.Material;
                    importedThickness = exported.ThicknessMm;
                }
                else if (!Path.GetExtension(file).Equals(".dxf", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException(AppLoc.T("Поддерживаются только DXF и листовые IPT.", "Only DXF and sheet-metal IPT files are supported."));

                bool mergeAll = uiSettings.MergeAllDxfLayersToCut;
                bool soft = uiSettings.SoftDxfImport;
                double stitchTol = uiSettings.ContourStitchToleranceMm;
                var inspection = await Task.Run(() => DxfLayerMapping.Inspect(importPath, soft));
                Dictionary<string, LayerOperation> layerMap;
                PartDefinition? preBuilt = null;
                bool preOpenSlits = false;
                if (mergeAll || inspection.Layers.Count == 1)
                {
                    layerMap = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase);
                    foreach (var l in inspection.Layers)
                        layerMap[l.Name] = LayerOperation.Cut;
                }
                else if (sharedMappings != null && inspection.Layers.Count == sharedMappings.Count &&
                    inspection.Layers.All(x => sharedMappings.ContainsKey(x.Name)))
                {
                    layerMap = new Dictionary<string, LayerOperation>(sharedMappings, StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    var res = await PromptLayersInWebViewAsync(inspection, null, isSingleFileEdit: false);
                    if (res == null || !res.Value.Applied) continue;
                    layerMap = res.Value.Assignments;
                    try { preBuilt = await Task.Run(() => BuildPartForImport(inspection, 1, layerMap, stitchTol, out preOpenSlits, soft)); }
                    catch (Exception ex)
                    {
                        errors.Add(Path.GetFileName(file) + ": " + ex.Message);
                        continue;
                    }
                    if (res.Value.ApplyForBatch)
                        sharedMappings = new Dictionary<string, LayerOperation>(layerMap, StringComparer.OrdinalIgnoreCase);
                }

                PartDefinition built;
                bool usedOpenSlits;
                if (preBuilt != null)
                {
                    built = preBuilt;
                    usedOpenSlits = preOpenSlits;
                }
                else
                {
                    bool localOpenSlits = false;
                    built = await Task.Run(() => BuildPartForImport(inspection, 1, layerMap, stitchTol, out localOpenSlits, soft));
                    usedOpenSlits = localOpenSlits;
                }
                if (usedOpenSlits) anyInteriorOpenCuts = true;
                if (built.SoftContours || inspection.Notes.Count > 0) anySoftNotes = true;
                if (importedMaterial != null)
                    built = built with { Name = Path.GetFileNameWithoutExtension(file), Material = importedMaterial, ThicknessMm = importedThickness };
                if (uiSettings.AutoParseFileNames)
                    built = FileNameMetadataParser.ApplyTo(built, file, uiSettings.FileNameTemplates);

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
            catch (Exception ex)
            {
                errors.Add(Path.GetFileName(file) + ": " + ex.Message);
            }
        }
        }

        bool autoApplied = false;
        double autoAppliedThk = 0;
        if (added > 0 || merged > 0)
        {
            session.ClearLayout("import", AppLoc.T($"Импорт: новых {added}, объединено {merged}", $"Import: {added} new, {merged} merged"));
            SyncStockConfigsFromParts();
            autoApplied = TryApplyAutoGapMargin(force: false, out autoAppliedThk);
        }
        preview.ClearHistory();
        UpdateList();
        UpdateView();
        if ((added > 0 || merged > 0) &&
            Environment.GetEnvironmentVariable("CONSYSTO_NO_CLOSE_PROMPT") != "1" &&
            parts.Any(p => IsUnspecifiedMaterial(p.Material) || p.ThicknessMm <= 0))
        {
            PostWebObject(new { type = "openUnresolvedModal" });
        }

        string msg = merged > 0
            ? AppLoc.T($"Импортировано: {added}, объединено с существующими: {merged}. Позиций: {parts.Count}.", $"Imported: {added}, merged with existing: {merged}. Unique parts: {parts.Count}.")
            : AppLoc.T($"Импортировано: {added}. Всего деталей: {parts.Count}.", $"Imported: {added}. Total parts: {parts.Count}.");
        if (autoApplied)
            msg += AppLoc.T($" Автозазор ({autoAppliedThk:0.#} мм): {(double)gap.Value:0.#} / {(double)margin.Value:0.#} мм.", $" Auto spacing ({autoAppliedThk:0.#} mm): {(double)gap.Value:0.#} / {(double)margin.Value:0.#} mm.");
        if (anySoftNotes)
            msg += AppLoc.T(" Применён мягкий импорт DXF (пропущены аннотации/авто-единицы/очистка).", " Soft DXF import applied (annotations/units/cleanup).");
        if (anyInteriorOpenCuts)
            msg += AppLoc.T(" Внутренние разомкнутые прорези сохранены на слое CUT.", " Interior open cut slits preserved on CUT.");
        if (errors.Count > 0) msg += AppLoc.T(" Отклонено: ", " Rejected: ") + string.Join("; ", errors.Take(4));
        SendWebToast(msg);
        if (errors.Count > 0 && Environment.GetEnvironmentVariable("CONSYSTO_NO_CLOSE_PROMPT") != "1")
        {
            string shown = string.Join("\n", errors.Take(15));
            if (errors.Count > 15)
                shown += AppLoc.T($"\n… и ещё {errors.Count - 15}", $"\n… and {errors.Count - 15} more");
            string summary = AppLoc.T(
                $"Проверка при добавлении DXF: принято {added + merged}, отклонено {errors.Count}.\n\nНепригодные для нестинга файлы не добавлены:\n{shown}",
                $"DXF import audit: accepted {added + merged}, rejected {errors.Count}.\n\nFiles not suitable for nesting were skipped:\n{shown}");
            MessageBox.Show(this, summary, AppLoc.T("Аудит импорта DXF", "DXF Import Audit"),
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
    private async Task EditLayersInteractiveAsync()
    {
        int index = SelectedPartIndex;
        if (index < 0 && parts.Count > 0) index = 0;
        if (index < 0 || index >= parts.Count)
        {
            SendWebToast(AppLoc.T("Сначала выберите деталь в списке.", "Select a part in the list first."));
            return;
        }
        try
        {
            bool useSoft = uiSettings.SoftDxfImport || parts[index].UsedSoftImport;
            var inspection = DxfLayerMapping.Inspect(parts[index].SourcePath, useSoft);
            var res = await PromptLayersInWebViewAsync(inspection, layerMaps[index], isSingleFileEdit: true);
            if (res == null || !res.Value.Applied) return;

            var map = res.Value.Assignments;
            var old = parts[index];
            var newer = BuildPartForImport(inspection, old.Quantity, map, uiSettings.ContourStitchToleranceMm, out bool usedOpenSlits, useSoft);
            parts[index] = newer with { Material = old.Material, ThicknessMm = old.ThicknessMm, AllowAutoMirror = old.AllowAutoMirror };
            CarryKitBaseOnReplace(old, parts[index]);
            layerMaps[index] = map;
            session.ClearLayout("layer-map", AppLoc.T($"Назначены слои для «{newer.Name}»", $"Layer mapping updated for \"{newer.Name}\""));
            preview.ClearHistory();
            UpdateList(index);
            UpdateView();
            string toast = AppLoc.T($"Для «{old.Name}» назначены операции исходным слоям.", $"Layer operations assigned for \"{old.Name}\".");
            if (usedOpenSlits)
                toast += AppLoc.T(" Внутренние разомкнутые прорези сохранены на слое CUT.", " Interior open cut slits preserved on CUT.");
            SendWebToast(toast);
        }
        catch (Exception ex)
        {
            SendWebToast(AppLoc.T("Слои DXF: ", "DXF Layers: ") + ex.Message);
        }
    }

    private void SendCostEstimate()
    {
        if (!webReady || webView == null || IsDisposed) return;
        try
        {
            var costSettings = uiSettings.ToCostCalculatorSettings();
            var report = CostCalculator.Calculate(parts, result, costSettings, uiSettings.ToProductionSettings());
            var companies = CompanyDirectoryStore.Load();
            var header = BuildCurrentReportHeader(companies);
            PostWebObject(new
            {
                type = "costEstimate",
                report,
                settings = new
                {
                    currencySymbol = costSettings.CurrencySymbol,
                    metalMode = (int)costSettings.MetalMode,
                    pricingMode = (int)costSettings.PricingMode,
                    machineHourRate = costSettings.MachineHourRate,
                    gasCostPerHour = costSettings.GasCostPerHour,
                    laserPowerKw = costSettings.LaserPowerKw,
                    assistGas = (int)costSettings.AssistGas,
                    dynamicsFactor = costSettings.DynamicsFactor,
                    availablePowers = LaserCuttingModes.StandardPowersKw,
                    includeBends = costSettings.IncludeBends,
                    defaultBendPrice = costSettings.DefaultBendPrice,
                    markupPercent = costSettings.MarkupPercent,
                    engravePricePerMeter = costSettings.EngravePricePerMeter,
                    sheetPrepPrice = costSettings.SheetPrepPrice,
                    metalMarkupPercent = costSettings.MetalMarkupPercent,
                    minimumOrderCost = costSettings.MinimumOrderCost,
                    vatPercent = costSettings.VatPercent,
                    priceList = costSettings.PriceList
                },
                reportHeader = header,
                companies
            });
        }
        catch (Exception ex)
        {
            SendWebToast(AppLoc.T("Ошибка расчёта сметы: ", "Cost estimate error: ") + ex.Message);
        }
    }

    private ReportHeaderInfo BuildCurrentReportHeader(IReadOnlyList<CompanyProfile>? companies = null)
    {
        companies ??= CompanyDirectoryStore.Load();
        var contractor = !string.IsNullOrWhiteSpace(uiSettings.ReportContractorId)
            ? companies.FirstOrDefault(c => string.Equals(c.Id, uiSettings.ReportContractorId, StringComparison.OrdinalIgnoreCase))
            : null;
        var customer = !string.IsNullOrWhiteSpace(uiSettings.ReportCustomerId)
            ? companies.FirstOrDefault(c => string.Equals(c.Id, uiSettings.ReportCustomerId, StringComparison.OrdinalIgnoreCase))
            : null;
        return new ReportHeaderInfo(
            uiSettings.ReportDocumentTitle,
            uiSettings.ReportDocumentNumber,
            DateTime.Now.ToString("dd.MM.yyyy"),
            uiSettings.ReportOrderTitle,
            uiSettings.ReportNotes,
            uiSettings.ReportContractorId,
            contractor,
            uiSettings.ReportCustomerId,
            customer);
    }

    private Dictionary<string, byte[]> BuildPartThumbnailsPng()
    {
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<PartDefinition> allParts = parts;
        if (result != null && result.Sheets.Count > 0)
            allParts = parts.Concat(result.Sheets.SelectMany(s => s.Placements).Select(pl => pl.Part));
        foreach (var p in allParts.Distinct(ReferenceEqualityComparer.Instance).Cast<PartDefinition>())
        {
            string key = $"{p.Name}|{p.Material}|{p.ThicknessMm:0.###}";
            if (map.ContainsKey(key)) continue;
            try
            {
                byte[] png = SheetPngRenderer.RenderPartThumbnailPng(p, 96, 72);
                map[key] = png;
                map.TryAdd(p.Name, png);
            }
            catch { }
        }
        return map;
    }

    private void UpdateReportHeaderFromPayload(JsonElement payload)
    {
        if (payload.TryGetProperty("documentTitle", out var dt) && dt.ValueKind == JsonValueKind.String)
            uiSettings.ReportDocumentTitle = (dt.GetString() ?? "").Trim();
        if (payload.TryGetProperty("documentNumber", out var dn) && dn.ValueKind == JsonValueKind.String)
            uiSettings.ReportDocumentNumber = (dn.GetString() ?? "").Trim();
        if (payload.TryGetProperty("orderTitle", out var ot) && ot.ValueKind == JsonValueKind.String)
            uiSettings.ReportOrderTitle = (ot.GetString() ?? "").Trim();
        if (payload.TryGetProperty("notes", out var nt) && nt.ValueKind == JsonValueKind.String)
            uiSettings.ReportNotes = (nt.GetString() ?? "").Trim();
        if (payload.TryGetProperty("contractorId", out var ci) && ci.ValueKind == JsonValueKind.String)
            uiSettings.ReportContractorId = (ci.GetString() ?? "").Trim();
        if (payload.TryGetProperty("customerId", out var zi) && zi.ValueKind == JsonValueKind.String)
            uiSettings.ReportCustomerId = (zi.GetString() ?? "").Trim();
        uiSettings.Save();
    }

    private void UpdateCostSettingsFromPayload(JsonElement payload)
    {
        if (payload.TryGetProperty("currencySymbol", out var cur) && cur.ValueKind == JsonValueKind.String)
        {
            string c = (cur.GetString() ?? "").Trim();
            if (!string.IsNullOrEmpty(c))
                uiSettings.CostCurrencySymbol = c;
        }
        if (payload.TryGetProperty("metalMode", out var mm) && mm.ValueKind == JsonValueKind.Number)
        {
            int m = mm.GetInt32();
            if (Enum.IsDefined(typeof(MetalCostMode), m))
                uiSettings.CostMetalMode = (MetalCostMode)m;
        }
        if (payload.TryGetProperty("pricingMode", out var pm) && pm.ValueKind == JsonValueKind.Number)
        {
            int pMode = pm.GetInt32();
            if (Enum.IsDefined(typeof(CuttingPricingMode), pMode))
                uiSettings.CostPricingMode = (CuttingPricingMode)pMode;
        }
        if (payload.TryGetProperty("machineHourRate", out var mhr) && mhr.ValueKind == JsonValueKind.Number)
            uiSettings.CostMachineHourRate = Math.Clamp(mhr.GetDouble(), 0, 1_000_000);
        if (payload.TryGetProperty("gasCostPerHour", out var gch) && gch.ValueKind == JsonValueKind.Number)
            uiSettings.CostGasCostPerHour = Math.Clamp(gch.GetDouble(), 0, 1_000_000);
        if (payload.TryGetProperty("laserPowerKw", out var lpk) && lpk.ValueKind == JsonValueKind.Number && lpk.GetDouble() > 0)
            uiSettings.LaserPowerKw = Math.Clamp(lpk.GetDouble(), 0.5, 30.0);
        if (payload.TryGetProperty("assistGas", out var ags) && ags.ValueKind == JsonValueKind.Number)
        {
            int agVal = ags.GetInt32();
            if (Enum.IsDefined(typeof(LaserAssistGas), agVal))
                uiSettings.LaserAssistGas = (LaserAssistGas)agVal;
        }
        if (payload.TryGetProperty("dynamicsFactor", out var dyn) && dyn.ValueKind == JsonValueKind.Number && dyn.GetDouble() >= 1.0)
            uiSettings.CuttingDynamicsFactor = Math.Clamp(dyn.GetDouble(), 1.0, 3.0);
        if (payload.TryGetProperty("includeBends", out var ib) && (ib.ValueKind == JsonValueKind.True || ib.ValueKind == JsonValueKind.False))
            uiSettings.CostIncludeBends = ib.GetBoolean();
        if (payload.TryGetProperty("defaultBendPrice", out var dbp) && dbp.ValueKind == JsonValueKind.Number)
            uiSettings.CostDefaultBendPrice = Math.Clamp(dbp.GetDouble(), 0, 1_000_000);
        if (payload.TryGetProperty("markupPercent", out var mp) && mp.ValueKind == JsonValueKind.Number)
            uiSettings.CostMarkupPercent = Math.Clamp(mp.GetDouble(), -99, 1000);
        if (payload.TryGetProperty("engravePricePerMeter", out var epm) && epm.ValueKind == JsonValueKind.Number)
            uiSettings.CostEngravePricePerMeter = Math.Clamp(epm.GetDouble(), 0, 1_000_000);
        if (payload.TryGetProperty("sheetPrepPrice", out var spp) && spp.ValueKind == JsonValueKind.Number)
            uiSettings.CostSheetPrepPrice = Math.Clamp(spp.GetDouble(), 0, 1_000_000);
        if (payload.TryGetProperty("metalMarkupPercent", out var mmp) && mmp.ValueKind == JsonValueKind.Number)
            uiSettings.CostMetalMarkupPercent = Math.Clamp(mmp.GetDouble(), -99, 500);
        if (payload.TryGetProperty("minimumOrderCost", out var moc) && moc.ValueKind == JsonValueKind.Number)
            uiSettings.CostMinimumOrderCost = Math.Clamp(moc.GetDouble(), 0, 100_000_000);
        if (payload.TryGetProperty("vatPercent", out var vp) && vp.ValueKind == JsonValueKind.Number)
            uiSettings.CostVatPercent = Math.Clamp(vp.GetDouble(), 0, 100);

        if (payload.TryGetProperty("priceList", out var pl) && pl.ValueKind == JsonValueKind.Array)
        {
            var next = new List<CuttingPriceRate>();
            foreach (var item in pl.EnumerateArray())
            {
                string mat = item.TryGetProperty("material", out var mProp) && mProp.ValueKind == JsonValueKind.String
                    ? (mProp.GetString() ?? "").Trim() : "";
                if (string.IsNullOrEmpty(mat)) continue;

                double thk = item.TryGetProperty("thicknessMm", out var tProp) && tProp.ValueKind == JsonValueKind.Number ? tProp.GetDouble() : 0;
                double cutP = item.TryGetProperty("cutPricePerMeter", out var cProp) && cProp.ValueKind == JsonValueKind.Number ? cProp.GetDouble() : 0;
                double prcP = item.TryGetProperty("piercePrice", out var pProp) && pProp.ValueKind == JsonValueKind.Number ? pProp.GetDouble() : 0;
                double kgP = item.TryGetProperty("metalPricePerKg", out var kProp) && kProp.ValueKind == JsonValueKind.Number ? kProp.GetDouble() : 0;
                double m2P = item.TryGetProperty("metalPricePerM2", out var m2Prop) && m2Prop.ValueKind == JsonValueKind.Number ? m2Prop.GetDouble() : 0;
                double bndP = item.TryGetProperty("bendPrice", out var bProp) && bProp.ValueKind == JsonValueKind.Number ? bProp.GetDouble() : 0;

                if (!double.IsFinite(thk) || thk < 0) continue;
                next.Add(new CuttingPriceRate(
                    mat,
                    Math.Round(thk, 3),
                    Math.Max(0, double.IsFinite(cutP) ? cutP : 0),
                    Math.Max(0, double.IsFinite(prcP) ? prcP : 0),
                    Math.Max(0, double.IsFinite(kgP) ? kgP : 0),
                    Math.Max(0, double.IsFinite(m2P) ? m2P : 0),
                    Math.Max(0, double.IsFinite(bndP) ? bndP : 0)));
            }
            if (next.Count > 0)
                uiSettings.CostPriceList = next;
        }
        uiSettings.Save();
    }

    private void ExportCostEstimateXlsx()
    {
        if (parts.Count == 0 && (result == null || result.Sheets.Count == 0))
        {
            SendWebToast(AppLoc.T("Нет деталей для расчёта сметы.", "No parts to calculate cost estimate."));
            return;
        }
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T("Сохранить смету (.xlsx)", "Save cost estimate (.xlsx)"),
            Filter = AppLoc.T("Таблица Excel (*.xlsx)|*.xlsx", "Excel workbook (*.xlsx)|*.xlsx"),
            DefaultExt = "xlsx",
            AddExtension = true,
            FileName = AppLoc.IsEnglish
                ? $"ConsystoNest_Estimate_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
                : $"ConsystoNest_Смета_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var costSettings = uiSettings.ToCostCalculatorSettings();
            var report = CostCalculator.Calculate(parts, result, costSettings, uiSettings.ToProductionSettings());
            CostEstimateExporter.ExportXlsx(dlg.FileName, report, costSettings.PriceList, BuildCurrentReportHeader(), BuildPartThumbnailsPng());
            SendWebToast(AppLoc.T("Смета XLSX сохранена.", "Estimate XLSX saved."));
        }
        catch (Exception ex)
        {
            SendWebToast(AppLoc.T("Ошибка экспорта сметы XLSX: ", "Estimate XLSX export error: ") + ex.Message);
        }
    }

    private void ExportPriceListDialog()
    {
        var costSettings = uiSettings.ToCostCalculatorSettings();
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T("Экспорт прайс-листа", "Export price list"),
            Filter = AppLoc.T("Таблица Excel (*.xlsx)|*.xlsx|Файл CSV (*.csv)|*.csv", "Excel workbook (*.xlsx)|*.xlsx|CSV file (*.csv)|*.csv"),
            DefaultExt = "xlsx",
            AddExtension = true,
            FileName = AppLoc.IsEnglish
                ? $"ConsystoNest_PriceList_{DateTime.Now:yyyyMMdd}.xlsx"
                : $"ConsystoNest_Прайс_{DateTime.Now:yyyyMMdd}.xlsx"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (Path.GetExtension(dlg.FileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                CostEstimateExporter.ExportPriceListCsv(dlg.FileName, costSettings.PriceList);
            else
                CostEstimateExporter.ExportPriceListXlsx(dlg.FileName, costSettings.PriceList, costSettings.CurrencySymbol);
            SendWebToast(AppLoc.T($"Прайс-лист сохранён ({costSettings.PriceList.Count} строк).", $"Price list saved ({costSettings.PriceList.Count} rows)."));
        }
        catch (Exception ex)
        {
            SendWebToast(AppLoc.T("Ошибка экспорта прайса: ", "Price export error: ") + ex.Message);
        }
    }

    private void ImportPriceListDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = AppLoc.T("Импорт прайс-листа (.xlsx / .csv)", "Import price list (.xlsx / .csv)"),
            Filter = AppLoc.T("Прайс-листы (*.xlsx;*.csv)|*.xlsx;*.csv|Все файлы (*.*)|*.*", "Price lists (*.xlsx;*.csv)|*.xlsx;*.csv|All files (*.*)|*.*")
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var imported = CostEstimateExporter.ImportPriceList(dlg.FileName);
            uiSettings.CostPriceList = imported.ToList();
            uiSettings.Save();
            SendCostEstimate();
            SendWebToast(AppLoc.T($"Импортировано тарифов: {imported.Count}.", $"Imported rates: {imported.Count}."));
        }
        catch (Exception ex)
        {
            SendWebToast(AppLoc.T("Ошибка импорта прайса: ", "Price import error: ") + ex.Message);
        }
    }

    private async Task ExportCostEstimatePdfAsync()
    {
        if (parts.Count == 0 && (result == null || result.Sheets.Count == 0))
        {
            SendWebToast(AppLoc.T("Нет деталей для расчёта сметы.", "No parts to calculate cost estimate."));
            return;
        }
        using var dlg = new SaveFileDialog
        {
            Title = AppLoc.T("Сохранить смету (.pdf)", "Save cost estimate (.pdf)"),
            Filter = AppLoc.T("Документ PDF (*.pdf)|*.pdf", "PDF document (*.pdf)|*.pdf"),
            DefaultExt = "pdf",
            AddExtension = true,
            FileName = AppLoc.IsEnglish
                ? $"ConsystoNest_Estimate_{DateTime.Now:yyyyMMdd_HHmm}.pdf"
                : $"ConsystoNest_Смета_{DateTime.Now:yyyyMMdd_HHmm}.pdf"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var costSettings = uiSettings.ToCostCalculatorSettings();
            var report = CostCalculator.Calculate(parts, result, costSettings, uiSettings.ToProductionSettings());
            string html = CostEstimateExporter.BuildPrintableHtml(report, null, BuildCurrentReportHeader());
            await PdfEstimateExporter.ExportHtmlToPdfAsync(dlg.FileName, html);
            SendWebToast(AppLoc.T("Смета PDF сохранена.", "Estimate PDF saved."));
        }
        catch (Exception ex)
        {
            SendWebToast(AppLoc.T("Ошибка экспорта сметы PDF: ", "Estimate PDF export error: ") + ex.Message);
        }
    }

    private void StartBackgroundUpdateCheck()
    {
        AppUpdateService.CleanupPreviousDownload();
        if (!uiSettings.CheckForUpdatesAutomatically) return;
        if (string.Equals(Environment.GetEnvironmentVariable("CONSYSTO_NO_CLOSE_PROMPT"), "1", StringComparison.Ordinal))
            return;

        _ = Task.Run(async () =>
        {
            await Task.Delay(2500).ConfigureAwait(false);
            var release = await AppUpdateService.CheckForUpdatesAsync().ConfigureAwait(false);
            if (release == null || release.Version <= AppUpdateService.CurrentVersion) return;
            bool skipped = string.Equals(
                AppUpdateService.FormatVersion(release.Version),
                uiSettings.SkippedUpdateVersion,
                StringComparison.OrdinalIgnoreCase);
            if (IsDisposed || !webReady) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (!IsDisposed && webReady)
                    {
                        SendWebState();
                        if (!skipped)
                        {
                            string verText = AppUpdateService.FormatVersion(release.Version);
                            SendWebToast(AppLoc.T(
                                $"Доступно обновление Consysto Nesting {verText} — нажмите «↻» в шапке.",
                                $"Consysto Nesting {verText} is available — click \"↻\" in the header."));
                        }
                    }
                });
            }
            catch { }
        });
    }
}


