using System.Diagnostics;
using System.Text.Json;
using Consysto.Nesting.Core;

namespace Consysto.Nesting.Ipc;

public sealed record InventorIptExport(string DxfPath, string Material, double ThicknessMm);

public interface INestingHostBridge
{
    string HostKind { get; }
    bool AllowDirectControl { get; }
    bool IsBusy { get; }
    string? LicenseError();
    string LicenseStatus { get; }

    NestingSessionOptions GetSessionOptions();
    void ApplySessionOptions(NestingSessionOptions updated);
    ProductionSettings GetProductionSettings();
    CostCalculatorSettings GetCostCalculatorSettings();
    LxdsExportOptions GetLxdsExportOptions();
    PartNumberingOptions GetPartNumberingOptions();
    byte[]? RenderSheetPng(NestingResult layout, int sheetIndex, IReadOnlyList<PartDefinition> parts,
        SheetRenderOptions options, out int widthPx, out int heightPx);

    Task<T> RunOnHostThreadAsync<T>(Func<T> action);
    void OnSessionMutated(string operation);

    Task<InventorIptExport?> TryExportInventorIptAsync(string iptPath, CancellationToken cancellationToken);

    int AppliedKitCount { get; }
    IReadOnlyDictionary<PartDefinition, int> GetKitBaseQuantities();
    void RecordKitFill(IReadOnlyDictionary<PartDefinition, int> baseQuantities, int kitsApplied, int? maxKits);
    bool ResetKitQuantities();

    CancellationToken BeginNestingOperation();
    void EndNestingOperation();
    bool CancelNestingOperation();
}

/// <summary>In-process host bridge used when running headless (without Desktop window)
/// or in unit/smoke tests.</summary>
public sealed class HeadlessHostBridge : INestingHostBridge
{
    private readonly LayoutWorkspace workspace;
    private readonly Func<string?>? licenseGuard;
    private readonly Func<string>? licenseStatusProvider;
    private readonly object gate = new();
    private readonly Func<NestingResult, int, IReadOnlyList<PartDefinition>, SheetRenderOptions, (byte[] Bytes, int W, int H)>? pngRenderer;
    private readonly ProductionSettings productionSettings;
    private readonly CostCalculatorSettings costSettings;
    private readonly LxdsExportOptions lxdsOptions;
    private readonly PartNumberingOptions numberingOptions;
    private NestingSessionOptions options;
    private Dictionary<PartDefinition, int> kitBaseQuantities = new(ReferenceEqualityComparer.Instance);
    private int appliedKitCount;
    private CancellationTokenSource? activeCts;

    public HeadlessHostBridge(
        LayoutWorkspace workspace,
        NestingSessionOptions? initialOptions = null,
        Func<string?>? licenseGuard = null,
        Func<string>? licenseStatusProvider = null,
        bool allowDirectControl = true,
        ProductionSettings? productionSettings = null,
        CostCalculatorSettings? costSettings = null,
        LxdsExportOptions? lxdsOptions = null,
        PartNumberingOptions? numberingOptions = null,
        Func<NestingResult, int, IReadOnlyList<PartDefinition>, SheetRenderOptions, (byte[] Bytes, int W, int H)>? pngRenderer = null)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        var loaded = (initialOptions == null || productionSettings == null || costSettings == null)
            ? NestingUserSettingsLoader.Load()
            : null;
        this.options = (initialOptions ?? loaded!.SessionOptions).Clone();
        this.productionSettings = productionSettings ?? loaded!.Production;
        this.costSettings = costSettings ?? loaded!.Cost;
        this.lxdsOptions = lxdsOptions ?? new LxdsExportOptions();
        this.numberingOptions = numberingOptions ?? new PartNumberingOptions(false, 15.0, 7.0);
        this.pngRenderer = pngRenderer;
        this.licenseGuard = licenseGuard;
        this.licenseStatusProvider = licenseStatusProvider;
        AllowDirectControl = allowDirectControl;
    }

    public string HostKind => "headless";
    public bool AllowDirectControl { get; }
    public bool IsBusy { get { lock (gate) return activeCts != null; } }
    public string? LicenseError() => licenseGuard?.Invoke();
    public string LicenseStatus => licenseStatusProvider?.Invoke() ?? (LicenseError() == null ? "Valid" : "Missing");

    public NestingSessionOptions GetSessionOptions()
    {
        lock (gate) return options.Clone();
    }

    public void ApplySessionOptions(NestingSessionOptions updated)
    {
        lock (gate) options = updated.Clone();
    }

    public ProductionSettings GetProductionSettings() => productionSettings;
    public CostCalculatorSettings GetCostCalculatorSettings() => costSettings;
    public LxdsExportOptions GetLxdsExportOptions() => lxdsOptions;
    public PartNumberingOptions GetPartNumberingOptions() => numberingOptions;

    public byte[]? RenderSheetPng(NestingResult layout, int sheetIndex, IReadOnlyList<PartDefinition> parts,
        SheetRenderOptions options, out int widthPx, out int heightPx)
    {
        if (pngRenderer == null)
        {
            widthPx = 0;
            heightPx = 0;
            return null;
        }
        var res = pngRenderer(layout, sheetIndex, parts, options);
        widthPx = res.W;
        heightPx = res.H;
        return res.Bytes;
    }

    public Task<T> RunOnHostThreadAsync<T>(Func<T> action)
    {
        lock (gate)
        {
            return Task.FromResult(action());
        }
    }

    public void OnSessionMutated(string operation) { }

    public int AppliedKitCount { get { lock (gate) return appliedKitCount; } }

    public IReadOnlyDictionary<PartDefinition, int> GetKitBaseQuantities()
    {
        lock (gate)
            return new Dictionary<PartDefinition, int>(kitBaseQuantities, ReferenceEqualityComparer.Instance);
    }

    public void RecordKitFill(IReadOnlyDictionary<PartDefinition, int> baseQuantities, int kitsApplied, int? maxKits)
    {
        lock (gate)
        {
            kitBaseQuantities = new Dictionary<PartDefinition, int>(baseQuantities, ReferenceEqualityComparer.Instance);
            appliedKitCount = kitsApplied;
        }
    }

    public bool ResetKitQuantities()
    {
        lock (gate)
        {
            if (appliedKitCount <= 0 || workspace.Session.Parts.Count == 0)
                return false;
            var updated = new List<PartDefinition>(workspace.Session.Parts.Count);
            foreach (var p in workspace.Session.Parts)
            {
                int baseQty = kitBaseQuantities.TryGetValue(p, out int q) && q > 0 ? q : 1;
                updated.Add(p with { Quantity = baseQty });
            }
            workspace.Session.Parts.Clear();
            workspace.Session.Parts.AddRange(updated);
            workspace.Session.ClearLayout("kit-reset", "Сброс комплектов к 1 комплекту");
            appliedKitCount = 0;
            kitBaseQuantities.Clear();
            return true;
        }
    }

    public CancellationToken BeginNestingOperation()
    {
        lock (gate)
        {
            if (activeCts != null)
                throw new NestingIpcException("Уже выполняется расчёт раскладки.");
            activeCts = new CancellationTokenSource();
            return activeCts.Token;
        }
    }

    public void EndNestingOperation()
    {
        lock (gate)
        {
            activeCts?.Dispose();
            activeCts = null;
        }
    }

    public bool CancelNestingOperation()
    {
        lock (gate)
        {
            if (activeCts == null) return false;
            try { activeCts.Cancel(); } catch { }
            return true;
        }
    }

    public async Task<InventorIptExport?> TryExportInventorIptAsync(string iptPath, CancellationToken cancellationToken)
    {
        string? bridge = FindInventorBridgePath();
        if (bridge == null)
            throw new NestingIpcException("Модуль импорта Inventor (.ipt) не найден рядом с Consysto.Nesting.Mcp.");

        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Consysto", "Nesting", "InventorImports");
        Directory.CreateDirectory(root);
        string folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string dxf = Path.Combine(folder, Path.GetFileNameWithoutExtension(iptPath) + ".dxf");

        var start = new ProcessStartInfo(bridge)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = folder
        };
        start.ArgumentList.Add("--export");
        start.ArgumentList.Add(Path.GetFullPath(iptPath));
        start.ArgumentList.Add(dxf);

        using var process = new Process { StartInfo = start };
        if (!process.Start())
            throw new InvalidOperationException("Не удалось запустить модуль импорта Inventor.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr)
                    ? $"Inventor завершил экспорт с кодом {process.ExitCode}."
                    : stderr.Trim());
            if (!File.Exists(dxf) || !File.Exists(dxf + ".json"))
                throw new IOException("Модуль Inventor не создал DXF и файл метаданных.");
            var meta = JsonSerializer.Deserialize<BridgeMetadata>(
                await File.ReadAllTextAsync(dxf + ".json", cancellationToken).ConfigureAwait(false),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (meta == null || !meta.Ok || !meta.SourceUnchanged || meta.ThicknessMm <= 0)
                throw new InvalidDataException("Проверка результата экспорта Inventor не пройдена.");
            return new InventorIptExport(dxf, meta.Material, meta.ThicknessMm);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { Directory.Delete(folder, true); } catch { }
            throw;
        }
    }

    private static string? FindInventorBridgePath()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "inventor-bridge", "Consysto.Nesting.InventorBridge.exe");
        if (File.Exists(local)) return local;
        string installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Consysto Nesting", "inventor-bridge", "Consysto.Nesting.InventorBridge.exe");
        return File.Exists(installed) ? installed : null;
    }

    private sealed record BridgeMetadata(bool Ok, string SourceFile, string Material, double ThicknessMm,
        bool SourceUnchanged, DateTimeOffset ExportedAtUtc);
}
