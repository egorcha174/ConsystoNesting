using System.Text.Json;
using Consysto.Nesting.Core;

namespace Consysto.Nesting.Ipc;

/// <summary>Maps bridge operations to workspace and host calls. The same router
/// serves the desktop window, headless MCP mode, and tests.</summary>
public sealed class NestingRouter
{
    private readonly INestingHostBridge host;
    private readonly string app;
    private readonly string version;

    public NestingRouter(LayoutWorkspace workspace, string app, string version, Func<string?>? licenseGuard = null)
        : this(workspace, new HeadlessHostBridge(workspace, licenseGuard: licenseGuard), app, version)
    {
    }

    public NestingRouter(LayoutWorkspace workspace, INestingHostBridge host, string app, string version)
    {
        Workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.app = app;
        this.version = version;
    }

    public LayoutWorkspace Workspace { get; }
    public INestingHostBridge Host => host;

    public object? Execute(string operation, JsonElement? arguments) =>
        ExecuteAsync(operation, arguments).GetAwaiter().GetResult();

    public async Task<object?> ExecuteAsync(string operation, JsonElement? arguments, CancellationToken cancellationToken = default)
    {
        switch (operation)
        {
            case NestingOperations.CancelNesting:
                return new
                {
                    ok = true,
                    cancelled = host.CancelNestingOperation()
                };

            case NestingOperations.ImportParts:
                return await ExecuteImportPartsAsync(arguments, cancellationToken).ConfigureAwait(false);

            case NestingOperations.RunNesting:
                return await ExecuteRunNestingAsync(arguments, cancellationToken).ConfigureAwait(false);

            case NestingOperations.ExportFiles:
                return await ExecuteExportFilesAsync(arguments, cancellationToken).ConfigureAwait(false);

            case NestingOperations.EstimateFolderQuote:
                return await ExecuteEstimateFolderQuoteAsync(arguments, cancellationToken).ConfigureAwait(false);

            default:
                return await host.RunOnHostThreadAsync(() => ExecuteSyncOnHostThread(operation, arguments))
                    .ConfigureAwait(false);
        }
    }

    private object? ExecuteSyncOnHostThread(string operation, JsonElement? arguments)
    {
        switch (operation)
        {
            case NestingOperations.Status:
            {
                var opts = host.GetSessionOptions();
                return new
                {
                    mode = host.HostKind,
                    app,
                    version,
                    processId = Environment.ProcessId,
                    revisionId = Workspace.Session.RevisionId,
                    hasLayout = Workspace.Session.Layout != null,
                    partCount = Workspace.Session.Parts.Count,
                    placementCount = Workspace.Session.TotalCount,
                    expectedCount = Workspace.Session.ExpectedCount,
                    busy = host.IsBusy,
                    allowDirectControl = host.AllowDirectControl,
                    hasPendingProposal = Workspace.Pending != null,
                    appliedKitCount = host.AppliedKitCount,
                    projectPath = opts.CurrentProjectPath,
                    licenseUnlocked = string.IsNullOrEmpty(host.LicenseError()),
                    licenseStatus = host.LicenseStatus,
                    options = new NestingOptionsDto(
                        opts.SheetWidthMm, opts.SheetHeightMm, opts.GapMm, opts.MarginMm,
                        opts.ReserveRightMm, opts.RotationStepDegrees, opts.MinimumRemnantDimensionMm)
                };
            }

            case NestingOperations.Session:
                return LayoutSnapshot.Session(Workspace.Session, app, version,
                    Environment.ProcessId, Workspace.Pending, host.GetSessionOptions());

            case NestingOperations.Geometry:
                return LayoutSnapshot.Geometry(Workspace.Session, Int(arguments, "partIndex"),
                    Number(arguments, "toleranceMm", 0.5),
                    Int(arguments, "maxPointsPerContour") ?? 400);

            case NestingOperations.Conflicts:
                return Workspace.Session.Layout == null
                    ? Array.Empty<ConflictDto>()
                    : LayoutSafety.InspectDetails(Workspace.Session.Layout)
                        .Select(c => new ConflictDto(c.Kind, c.SheetIndex, c.IndexA, c.IndexB,
                            c.PartA, c.PartB, c.Reason)).ToArray();

            case NestingOperations.History:
                return LayoutSnapshot.History(Workspace.Session,
                    Int(arguments, "limit") ?? 50);

            case NestingOperations.Evaluate:
                return LayoutSnapshot.Evaluate(Workspace.Session);

            case NestingOperations.RenderSheet:
                return ExecuteRenderSheet(arguments);

            case NestingOperations.ProductionReport:
                return ExecuteProductionReport(arguments);

            case NestingOperations.CalculateCost:
                return ExecuteCalculateCost(arguments);

            case NestingOperations.OpenProject:
            {
                RequireLicense();
                EnsureNotBusy();
                string rawPath = Text(arguments, "path")
                    ?? throw new NestingIpcException("Не указан путь к файлу проекта (path).");
                string fullPath = Path.GetFullPath(rawPath);
                if (!File.Exists(fullPath))
                    throw new NestingIpcException("Файл проекта не найден: " + fullPath);

                string ext = Path.GetExtension(fullPath).ToLowerInvariant();
                LoadedNestingProject loaded = ext switch
                {
                    ".cnest" => NestingProjectStore.Load(fullPath),
                    ".lxds" => LxdsProjectReader.Load(fullPath).Project,
                    ".nsp" => NspProjectReader.Load(fullPath).Project,
                    ".pwj5" => Pwj5ProjectReader.Load(fullPath).Project,
                    _ => throw new NestingIpcException($"Неподдерживаемый формат проекта: {ext}. Ожидается .cnest, .lxds, .nsp или .pwj5.")
                };

                Workspace.Session.LoadProject(loaded.Parts, loaded.LayerMaps, loaded.Layout,
                    $"Открыт проект {Path.GetFileName(fullPath)}");

                var opts = host.GetSessionOptions();
                opts.SheetWidthMm = loaded.Layout.Options.SheetWidthMm;
                opts.SheetHeightMm = loaded.Layout.Options.SheetHeightMm;
                opts.GapMm = loaded.Layout.Options.GapMm;
                opts.MarginMm = loaded.Layout.Options.MarginMm;
                opts.CurrentProjectPath = fullPath;
                host.ApplySessionOptions(opts);
                host.OnSessionMutated(operation);

                return new
                {
                    ok = true,
                    path = fullPath,
                    partCount = Workspace.Session.Parts.Count,
                    placementCount = Workspace.Session.TotalCount,
                    sheetCount = Workspace.Session.Layout?.Sheets.Count ?? 0,
                    revisionId = Workspace.Session.RevisionId,
                    evaluation = LayoutSnapshot.Evaluate(Workspace.Session)
                };
            }

            case NestingOperations.SaveProject:
            {
                RequireLicense();
                if (Workspace.Session.Layout == null)
                    throw new NestingIpcException("Нельзя сохранить проект: раскладка не создана.");
                string rawPath = Text(arguments, "path")
                    ?? throw new NestingIpcException("Не указан путь сохранения проекта (path).");
                bool overwrite = Bool(arguments, "overwrite");
                bool allowDraft = Bool(arguments, "allowDraft");
                string fullPath = Path.GetFullPath(rawPath);
                if (!fullPath.EndsWith(".cnest", StringComparison.OrdinalIgnoreCase))
                    fullPath += ".cnest";
                if (File.Exists(fullPath) && !overwrite)
                    throw new NestingIpcException("Файл уже существует. Передайте overwrite=true для перезаписи.");

                NestingProjectStore.Save(fullPath, Workspace.Session.Parts, Workspace.Session.LayerMaps,
                    Workspace.Session.Layout, allowDraft);

                var opts = host.GetSessionOptions();
                opts.CurrentProjectPath = fullPath;
                host.ApplySessionOptions(opts);

                return new
                {
                    ok = true,
                    path = fullPath,
                    revisionId = Workspace.Session.RevisionId
                };
            }

            case NestingOperations.UpdatePart:
            {
                RequireLicense();
                EnsureDirectControlIfDesktop();
                EnsureNotBusy();
                bool all = Bool(arguments, "all");
                int? partIndex = Int(arguments, "partIndex");
                if (all && partIndex.HasValue)
                    throw new NestingIpcException("Укажите либо all=true, либо partIndex.");
                if (!all && !partIndex.HasValue)
                    throw new NestingIpcException("Укажите partIndex или all=true.");

                int? qty = Int(arguments, "quantity");
                string? mat = Text(arguments, "material");
                double? thick = NullableNumber(arguments, "thicknessMm");
                bool? mirror = NullableBool(arguments, "allowAutoMirror");
                int? bends = Int(arguments, "bendCount");

                int changedCount;
                bool layoutCleared;
                if (all)
                {
                    (changedCount, layoutCleared) = Workspace.Session.UpdateAllParts(qty, mat, thick, mirror, bends);
                }
                else
                {
                    (bool ch, layoutCleared) = Workspace.Session.UpdatePart(partIndex!.Value, qty, mat, thick, mirror, bends);
                    changedCount = ch ? 1 : 0;
                }

                if (changedCount > 0)
                    host.OnSessionMutated(operation);

                return new
                {
                    ok = true,
                    changedParts = changedCount,
                    layoutCleared,
                    revisionId = Workspace.Session.RevisionId
                };
            }

            case NestingOperations.RemoveParts:
            {
                RequireLicense();
                EnsureDirectControlIfDesktop();
                EnsureNotBusy();
                bool clearAll = Bool(arguments, "clearAll");
                if (clearAll)
                {
                    Workspace.Session.ClearAll("Очистка проекта через MCP");
                    var opts = host.GetSessionOptions();
                    opts.CurrentProjectPath = null;
                    host.ApplySessionOptions(opts);
                    host.OnSessionMutated(operation);
                    return new
                    {
                        ok = true,
                        removed = -1,
                        clearedAll = true,
                        partCount = 0,
                        revisionId = Workspace.Session.RevisionId
                    };
                }

                int[] indices = IntArray(arguments, "partIndices");
                int removed = Workspace.Session.RemoveParts(indices);
                if (removed > 0)
                    host.OnSessionMutated(operation);
                return new
                {
                    ok = true,
                    removed,
                    clearedAll = false,
                    partCount = Workspace.Session.Parts.Count,
                    revisionId = Workspace.Session.RevisionId
                };
            }

            case NestingOperations.SetSheetOptions:
            {
                RequireLicense();
                EnsureDirectControlIfDesktop();
                EnsureNotBusy();
                var opts = host.GetSessionOptions();

                double w = NullableNumber(arguments, "widthMm") ?? opts.SheetWidthMm;
                double h = NullableNumber(arguments, "heightMm") ?? opts.SheetHeightMm;
                double g = NullableNumber(arguments, "gapMm") ?? opts.GapMm;
                double m = NullableNumber(arguments, "marginMm") ?? opts.MarginMm;
                double reserve = NullableNumber(arguments, "reserveRightMm") ?? opts.ReserveRightMm;
                int rotStep = Int(arguments, "rotationStepDeg") ?? opts.RotationStepDegrees;
                double minRem = NullableNumber(arguments, "minRemnantMm") ?? opts.MinimumRemnantDimensionMm;

                if (w <= 0 || h <= 0 || g < 0 || m < 0)
                    throw new NestingIpcException("Недопустимые размеры листа, зазора или отступа.");
                if (2 * m >= Math.Min(w, h))
                    throw new NestingIpcException("Отступ от края листа слишком велик для заданного размера.");
                if (reserve < 0 || reserve >= w - 2 * m)
                    throw new NestingIpcException("Полоса справа должна быть >= 0 и меньше полезной ширины листа.");
                if (rotStep is not (90 or 45 or 30 or 15 or 1))
                    throw new NestingIpcException("Шаг угла должен быть одним из: 90, 45, 30, 15, 1.");
                if (minRem < 0 || minRem > 10000)
                    throw new NestingIpcException("Минимальный размер делового остатка должен быть от 0 до 10000 мм.");

                bool sheetGeomChanged =
                    Math.Abs(w - opts.SheetWidthMm) > 1e-6 ||
                    Math.Abs(h - opts.SheetHeightMm) > 1e-6 ||
                    Math.Abs(g - opts.GapMm) > 1e-6 ||
                    Math.Abs(m - opts.MarginMm) > 1e-6;

                opts.SheetWidthMm = w;
                opts.SheetHeightMm = h;
                opts.GapMm = g;
                opts.MarginMm = m;
                opts.ReserveRightMm = reserve;
                opts.RotationStepDegrees = rotStep;
                opts.MinimumRemnantDimensionMm = minRem;

                bool layoutCleared = false;
                if (sheetGeomChanged && Workspace.Session.Layout != null)
                {
                    Workspace.Session.ClearLayout("sheet-options", "Изменены параметры листа");
                    layoutCleared = true;
                }

                host.ApplySessionOptions(opts);
                host.OnSessionMutated(operation);
                return new
                {
                    ok = true,
                    layoutCleared,
                    revisionId = Workspace.Session.RevisionId,
                    options = new NestingOptionsDto(w, h, g, m, reserve, rotStep, minRem)
                };
            }

            case NestingOperations.ResetKitQuantities:
            {
                RequireLicense();
                EnsureDirectControlIfDesktop();
                EnsureNotBusy();
                bool reset = host.ResetKitQuantities();
                if (reset) host.OnSessionMutated(operation);
                return new
                {
                    ok = true,
                    reset,
                    partCount = Workspace.Session.Parts.Count,
                    expectedCount = Workspace.Session.ExpectedCount,
                    revisionId = Workspace.Session.RevisionId
                };
            }

            case NestingOperations.ExperimentCreate:
                RequireLicense();
                return LayoutSnapshot.Experiment(Workspace.CreateExperiment());

            case NestingOperations.ExperimentEvaluate:
                return LayoutSnapshot.Experiment(Required(arguments));

            case NestingOperations.ExperimentMove:
            {
                RequireLicense();
                var experiment = RequiredMutable(arguments);
                Apply(experiment.Move(Ids(arguments), Number(arguments, "dx", 0),
                    Number(arguments, "dy", 0)));
                return LayoutSnapshot.Experiment(experiment);
            }

            case NestingOperations.ExperimentRotate:
            {
                RequireLicense();
                var experiment = RequiredMutable(arguments);
                Apply(experiment.Rotate(Ids(arguments), Number(arguments, "degrees", 0),
                    Bool(arguments, "individually")));
                return LayoutSnapshot.Experiment(experiment);
            }

            case NestingOperations.ExperimentMirror:
            {
                RequireLicense();
                var experiment = RequiredMutable(arguments);
                Apply(experiment.Mirror(Ids(arguments)));
                return LayoutSnapshot.Experiment(experiment);
            }

            case NestingOperations.ExperimentSet:
            {
                RequireLicense();
                var experiment = RequiredMutable(arguments);
                var id = GuidArgument(arguments, "placementId");
                Apply(experiment.SetPlacement(id, Number(arguments, "x", double.NaN),
                    Number(arguments, "y", double.NaN), Number(arguments, "angle", 0),
                    Bool(arguments, "mirrored"), Int(arguments, "sheetIndex")));
                return LayoutSnapshot.Experiment(experiment);
            }

            case NestingOperations.ExperimentBatchSet:
            {
                RequireLicense();
                var experiment = RequiredMutable(arguments);
                var updates = BatchUpdates(arguments);
                Apply(experiment.BatchSetPlacements(updates));
                return LayoutSnapshot.Experiment(experiment);
            }

            case NestingOperations.ExperimentAddSheet:
            {
                RequireLicense();
                var experiment = RequiredMutable(arguments);
                int sheetIndex = experiment.AddSheet(
                    Text(arguments, "material"),
                    NullableNumber(arguments, "thicknessMm"));
                return new { sheetIndex, experiment = LayoutSnapshot.Experiment(experiment) };
            }

            case NestingOperations.ExperimentRemoveEmptySheets:
            {
                RequireLicense();
                var experiment = RequiredMutable(arguments);
                int removed = experiment.RemoveEmptySheets();
                return new { removedSheets = removed, experiment = LayoutSnapshot.Experiment(experiment) };
            }

            case NestingOperations.ExperimentDiscard:
            {
                var id = GuidArgument(arguments, "experimentId");
                if (!Workspace.DiscardExperiment(id))
                    throw new NestingIpcException("Эксперимент не найден.");
                return new { ok = true };
            }

            case NestingOperations.PartPermission:
            {
                RequireLicense();
                bool allowed = Bool(arguments, "allowed");
                int changed = Bool(arguments, "all")
                    ? Workspace.Session.SetMirrorPermissionAll(allowed)
                    : Workspace.Session.SetMirrorPermission(
                        Int(arguments, "partIndex")
                        ?? throw new NestingIpcException("Не указан partIndex."),
                        allowed);
                if (changed > 0)
                    host.OnSessionMutated(operation);
                return new
                {
                    ok = true,
                    changedParts = changed,
                    revision = Workspace.Session.RevisionId
                };
            }

            case NestingOperations.ExperimentPropose:
            {
                RequireLicense();
                var id = GuidArgument(arguments, "experimentId");
                var expected = Text(arguments, "expectedRevision")
                    ?? throw new NestingIpcException(
                        "Не указана ревизия, на которой посчитан эксперимент.");
                Apply(Workspace.Propose(id, expected, Text(arguments, "note")));
                return new
                {
                    status = "pending-operator-confirmation",
                    message = "Предложение показано оператору в окне Consysto Nesting. " +
                        "Раскладка изменится только после нажатия «Применить».",
                    proposal = Workspace.Pending == null ? null :
                        LayoutSnapshot.Proposal(Workspace.Pending)
                };
            }

            default:
                throw new NestingIpcException(
                    "Неизвестная операция моста нестинга: " + operation);
        }
    }

    private object ExecuteRenderSheet(JsonElement? arguments)
    {
        int sheetIndex = Int(arguments, "sheetIndex") ?? 0;
        string format = (Text(arguments, "format") ?? "png").Trim().ToLowerInvariant();
        if (format is not ("png" or "svg"))
            throw new NestingIpcException("Недопустимый формат рендера. Ожидается png или svg.");
        string source = (Text(arguments, "source") ?? "live").Trim().ToLowerInvariant();
        int widthPx = Math.Clamp(Int(arguments, "widthPx") ?? 1400, 320, 3200);
        bool showNumbers = NullableBool(arguments, "showPartNumbers") ?? true;
        bool showRemnants = NullableBool(arguments, "showRemnants") ?? true;
        bool showConflicts = NullableBool(arguments, "showConflicts") ?? true;
        string? outputPath = Text(arguments, "outputPath");
        bool overwrite = Bool(arguments, "overwrite");

        NestingResult? targetLayout;
        IReadOnlyList<PartDefinition> targetParts = Workspace.Session.Parts;
        HashSet<Guid>? highlighted = null;

        switch (source)
        {
            case "live":
                targetLayout = Workspace.Session.Layout;
                break;
            case "proposal":
                if (Workspace.Pending == null)
                    throw new NestingIpcException("Нет активного предложения ИИ.");
                targetLayout = Workspace.Pending.Layout;
                highlighted = LayoutWorkspace.ChangedIds(Workspace.Session.Layout, targetLayout).ToHashSet();
                break;
            case "experiment":
                var exp = Required(arguments);
                targetLayout = exp.Layout;
                targetParts = exp.Parts;
                highlighted = LayoutWorkspace.ChangedIds(Workspace.Session.Layout, targetLayout).ToHashSet();
                break;
            default:
                throw new NestingIpcException("Недопустимый источник (source). Ожидается live, proposal или experiment.");
        }

        if (targetLayout == null || targetLayout.Sheets.Count == 0)
            throw new NestingIpcException("Раскладка не создана.");
        if (sheetIndex < 0 || sheetIndex >= targetLayout.Sheets.Count)
            throw new NestingIpcException($"Лист {sheetIndex} не найден (всего листов: {targetLayout.Sheets.Count}).");

        string? resolvedOut = null;
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            resolvedOut = Path.GetFullPath(outputPath);
            EnsureSafeOutputPath(resolvedOut, Workspace.Session.Parts, overwrite);
        }

        var prod = host.GetProductionSettings();
        var renderOpts = new SheetRenderOptions(
            widthPx, showNumbers, showRemnants, showConflicts,
            prod.KerfAllowanceMm, prod.MinimumRemnantDimensionMm, highlighted);

        if (format == "svg")
        {
            var svgOut = SheetSvgRenderer.Render(targetLayout, sheetIndex, targetParts, renderOpts);
            if (resolvedOut != null)
            {
                var dir = Path.GetDirectoryName(resolvedOut);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(resolvedOut, svgOut.Svg, new System.Text.UTF8Encoding(false));
            }
            return new
            {
                ok = true,
                format = "svg",
                source,
                sheetIndex,
                widthPx = svgOut.WidthPx,
                heightPx = svgOut.HeightPx,
                placementCount = svgOut.PlacementCount,
                conflictCount = svgOut.ConflictCount,
                remnantCount = svgOut.RemnantCount,
                outputPath = resolvedOut,
                svg = svgOut.Svg
            };
        }

        byte[]? pngBytes = host.RenderSheetPng(targetLayout, sheetIndex, targetParts, renderOpts, out int pngW, out int pngH);
        if (pngBytes == null)
            throw new NestingIpcException("PNG-рендерер недоступен в этом хосте; используйте format='svg'.");

        if (resolvedOut != null)
        {
            var dir = Path.GetDirectoryName(resolvedOut);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(resolvedOut, pngBytes);
        }

        var svgMeta = SheetSvgRenderer.Render(targetLayout, sheetIndex, targetParts, renderOpts);
        return new
        {
            ok = true,
            format = "png",
            source,
            sheetIndex,
            widthPx = pngW,
            heightPx = pngH,
            placementCount = svgMeta.PlacementCount,
            conflictCount = svgMeta.ConflictCount,
            remnantCount = svgMeta.RemnantCount,
            byteLength = pngBytes.Length,
            outputPath = resolvedOut,
            base64 = Convert.ToBase64String(pngBytes)
        };
    }

    private object ExecuteProductionReport(JsonElement? arguments)
    {
        if (Workspace.Session.Layout == null)
            throw new NestingIpcException("Раскладка не создана.");
        var report = ProductionAnalysis.BuildReport(
            Workspace.Session.Parts, Workspace.Session.Layout, host.GetProductionSettings());
        int? sheetIndex = Int(arguments, "sheetIndex");
        if (sheetIndex.HasValue)
        {
            if (sheetIndex.Value < 0 || sheetIndex.Value >= report.Sheets.Count)
                throw new NestingIpcException($"Лист {sheetIndex.Value} не найден.");
            return new
            {
                ok = true,
                sheetIndex = sheetIndex.Value,
                report = report with { Sheets = new[] { report.Sheets[sheetIndex.Value] } }
            };
        }
        return new { ok = true, report };
    }

    private object ExecuteCalculateCost(JsonElement? arguments)
    {
        if (Workspace.Session.Parts.Count == 0)
            throw new NestingIpcException("Нет деталей для расчёта стоимости.");
        var baseCost = host.GetCostCalculatorSettings();
        var prod = host.GetProductionSettings();

        string currency = Text(arguments, "currency") ?? baseCost.CurrencySymbol;
        var metalMode = baseCost.MetalMode;
        string? rawMetalMode = Text(arguments, "metalCostMode");
        if (!string.IsNullOrWhiteSpace(rawMetalMode))
        {
            metalMode = rawMetalMode.Trim().ToLowerInvariant() switch
            {
                "part_mass" or "partmass" => MetalCostMode.PartMass,
                "blank_mass" or "blankmass" => MetalCostMode.BlankMass,
                "sheet_area" or "sheetarea" => MetalCostMode.SheetArea,
                "none" => MetalCostMode.None,
                _ => throw new NestingIpcException("Недопустимый metalCostMode. Ожидается part_mass, blank_mass, sheet_area или none.")
            };
        }

        CuttingPriceRate[] rates = baseCost.PriceList.ToArray();
        if (arguments is { } argsObj && argsObj.ValueKind == JsonValueKind.Object &&
            argsObj.TryGetProperty("customRates", out var ratesEl) && ratesEl.ValueKind == JsonValueKind.Array)
        {
            var custom = new List<CuttingPriceRate>();
            foreach (var item in ratesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                custom.Add(new CuttingPriceRate(
                    Text(item, "material") ?? Text(item, "materialPattern") ?? "*",
                    Number(item, "thicknessMm", 0),
                    Number(item, "cutPricePerMeter", 0),
                    Number(item, "piercePrice", 0),
                    Number(item, "metalPricePerKg", 0),
                    Number(item, "metalPricePerM2", 0),
                    Number(item, "bendPrice", 0)));
            }
            if (custom.Count > 0) rates = custom.ToArray();
        }

        var pricingMode = baseCost.PricingMode;
        string? rawPricingMode = Text(arguments, "pricingMode");
        if (!string.IsNullOrWhiteSpace(rawPricingMode))
        {
            pricingMode = rawPricingMode.Trim().ToLowerInvariant() switch
            {
                "price_list" or "pricelist" => CuttingPricingMode.PriceList,
                "machine_hour" or "machinehour" => CuttingPricingMode.MachineHour,
                _ => throw new NestingIpcException("Недопустимый pricingMode. Ожидается price_list или machine_hour.")
            };
        }

        double laserPowerKw = Math.Clamp(NullableNumber(arguments, "laserPowerKw") ?? baseCost.LaserPowerKw, 0.5, 30.0);
        double dynamicsFactor = Math.Clamp(NullableNumber(arguments, "dynamicsFactor") ?? baseCost.DynamicsFactor, 1.0, 3.0);
        double machineHourRate = Math.Clamp(NullableNumber(arguments, "machineHourRate") ?? baseCost.MachineHourRate, 0, 1_000_000);
        string? rawGas = Text(arguments, "assistGas");
        var assistGas = !string.IsNullOrWhiteSpace(rawGas)
            ? LaserCuttingModes.ParseGas(rawGas)
            : baseCost.AssistGas;

        var effective = new CostCalculatorSettings(
            string.IsNullOrWhiteSpace(currency) ? "₽" : currency.Trim(),
            metalMode,
            NullableBool(arguments, "includeBends") ?? baseCost.IncludeBends,
            Math.Clamp(NullableNumber(arguments, "defaultBendPrice") ?? baseCost.DefaultBendPrice, 0, 1_000_000),
            Math.Clamp(NullableNumber(arguments, "markupPercent") ?? baseCost.MarkupPercent, -99, 1000),
            rates,
            Math.Clamp(NullableNumber(arguments, "engravePricePerMeter") ?? baseCost.EngravePricePerMeter, 0, 1_000_000),
            Math.Clamp(NullableNumber(arguments, "sheetPrepPrice") ?? baseCost.SheetPrepPrice, 0, 1_000_000),
            Math.Clamp(NullableNumber(arguments, "metalMarkupPercent") ?? baseCost.MetalMarkupPercent, -99, 500),
            Math.Clamp(NullableNumber(arguments, "minimumOrderCost") ?? baseCost.MinimumOrderCost, 0, 100_000_000),
            Math.Clamp(NullableNumber(arguments, "vatPercent") ?? baseCost.VatPercent, 0, 100),
            pricingMode,
            machineHourRate,
            dynamicsFactor,
            laserPowerKw,
            assistGas,
            baseCost.GasCostPerHour);

        var report = CostCalculator.Calculate(Workspace.Session.Parts, Workspace.Session.Layout, effective, prod);
        return new { ok = true, cost = report };
    }

    private async Task<object?> ExecuteExportFilesAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        string format = (Text(arguments, "format") ?? "").Trim().ToLowerInvariant();
        if (format is not ("dxf" or "lxds" or "nsp" or "xlsx_production" or "xlsx_cost" or "xlsx_numbering" or "png" or "svg"))
            throw new NestingIpcException(
                "Недопустимый формат экспорта. Ожидается dxf, lxds, nsp, xlsx_production, xlsx_cost, xlsx_numbering, png или svg.");

        string rawDir = Text(arguments, "outputDir")
            ?? throw new NestingIpcException("Не указана папка вывода (outputDir).");
        string outputDir = Path.GetFullPath(rawDir);
        string prefix = SanitizePrefix(Text(arguments, "fileNamePrefix") ?? "nesting");
        bool includeRemnants = NullableBool(arguments, "includeRemnantCuts") ?? true;
        bool overwrite = Bool(arguments, "overwrite");
        int[]? requestedSheets = OptionalIntArray(arguments, "sheetIndices");

        var snap = await host.RunOnHostThreadAsync(() =>
        {
            RequireLicense();
            EnsureNotBusy();
            var partsSnap = Workspace.Session.Parts.ToArray();
            var layoutSnap = Workspace.Session.Layout;
            var prod = host.GetProductionSettings();
            var cost = host.GetCostCalculatorSettings();
            var lxds = host.GetLxdsExportOptions();
            var num = host.GetPartNumberingOptions();
            return (partsSnap, layoutSnap, prod, cost, lxds, num);
        }).ConfigureAwait(false);

        bool needsLayout = format is not ("xlsx_cost" or "xlsx_numbering");
        if (needsLayout && snap.layoutSnap == null)
            throw new NestingIpcException("Нельзя экспортировать: раскладка не создана.");
        if (snap.partsSnap.Length == 0 && snap.layoutSnap == null)
            throw new NestingIpcException("Нет деталей для экспорта.");

        if (format is "dxf" or "lxds" or "nsp" or "pwj5")
        {
            if (!LayoutSafety.ValidateAll(snap.layoutSnap!, out string reason))
                throw new NestingIpcException("Экспорт заблокирован из-за ошибок раскладки: " + reason);
        }

        var numOpts = NullableBool(arguments, "includePartNumbers") is bool incNum
            ? snap.num with { Enabled = incNum }
            : snap.num;
        var remOpts = new RemnantCutOptions(includeRemnants, snap.prod.KerfAllowanceMm,
            snap.prod.MinimumRemnantDimensionMm, Math.Max(8.0, numOpts.TextHeightMm));

        int[] sheetIndices = requestedSheets ??
            (snap.layoutSnap == null ? Array.Empty<int>() : Enumerable.Range(0, snap.layoutSnap.Sheets.Count).ToArray());

        foreach (int si in sheetIndices)
        {
            if (snap.layoutSnap == null || si < 0 || si >= snap.layoutSnap.Sheets.Count)
                throw new NestingIpcException($"Лист {si} не найден.");
        }

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(outputDir);
            var exported = new List<object>();

            void RecordFile(string filePath, int? sheetIdx = null)
            {
                exported.Add(new
                {
                    path = filePath,
                    sizeBytes = new FileInfo(filePath).Length,
                    sheetIndex = sheetIdx
                });
            }

            switch (format)
            {
                case "dxf":
                    foreach (int si in sheetIndices)
                    {
                        string filePath = Path.Combine(outputDir, sheetIndices.Length == 1 ? $"{prefix}.dxf" : $"{prefix}_S{si + 1}.dxf");
                        EnsureSafeOutputPath(filePath, snap.partsSnap, overwrite);
                        DxfSheetWriter.Export(snap.layoutSnap!, si, filePath, numOpts, snap.partsSnap, remOpts);
                        RecordFile(filePath, si);
                    }
                    break;

                case "lxds":
                {
                    string filePath = Path.Combine(outputDir, $"{prefix}.lxds");
                    EnsureSafeOutputPath(filePath, snap.partsSnap, overwrite);
                    LxdsSheetWriter.Export(snap.layoutSnap!, filePath, numOpts, snap.partsSnap, snap.lxds, remOpts);
                    RecordFile(filePath);
                    break;
                }

                case "nsp":
                {
                    var nspOpts = new NspExportOptions(Cam: snap.lxds.Cam);
                    foreach (int si in sheetIndices)
                    {
                        string filePath = Path.Combine(outputDir, sheetIndices.Length == 1 ? $"{prefix}.nsp" : $"{prefix}_S{si + 1}.nsp");
                        EnsureSafeOutputPath(filePath, snap.partsSnap, overwrite);
                        NspSheetWriter.Export(snap.layoutSnap!, si, filePath, numOpts, snap.partsSnap, nspOpts, remOpts);
                        RecordFile(filePath, si);
                    }
                    break;
                }

                case "pwj5":
                {
                    var pwjOpts = new Pwj5ExportOptions();
                    foreach (int si in sheetIndices)
                    {
                        string filePath = Path.Combine(outputDir, sheetIndices.Length == 1 ? $"{prefix}.pwj5" : $"{prefix}_S{si + 1}.pwj5");
                        EnsureSafeOutputPath(filePath, snap.partsSnap, overwrite);
                        Pwj5SheetWriter.Export(snap.layoutSnap!, si, filePath, numOpts, snap.partsSnap, pwjOpts, remOpts);
                        RecordFile(filePath, si);
                    }
                    break;
                }

                case "xlsx_production":
                {
                    string filePath = Path.Combine(outputDir, $"{prefix}_production.xlsx");
                    EnsureSafeOutputPath(filePath, snap.partsSnap, overwrite);
                    var report = ProductionAnalysis.BuildReport(snap.partsSnap, snap.layoutSnap!, snap.prod);
                    ProductionReportExporter.ExportXlsx(filePath, report);
                    RecordFile(filePath);
                    break;
                }

                case "xlsx_cost":
                {
                    string filePath = Path.Combine(outputDir, $"{prefix}_cost.xlsx");
                    EnsureSafeOutputPath(filePath, snap.partsSnap, overwrite);
                    var costReport = CostCalculator.Calculate(snap.partsSnap, snap.layoutSnap, snap.cost, snap.prod);
                    CostEstimateExporter.ExportXlsx(filePath, costReport, snap.cost.PriceList);
                    RecordFile(filePath);
                    break;
                }

                case "xlsx_numbering":
                {
                    string filePath = Path.Combine(outputDir, $"{prefix}_numbering.xlsx");
                    EnsureSafeOutputPath(filePath, snap.partsSnap, overwrite);
                    PartNumberingTableExporter.ExportXlsx(filePath, snap.partsSnap, snap.layoutSnap, numOpts);
                    RecordFile(filePath);
                    break;
                }

                case "svg":
                case "png":
                {
                    var renderOpts = new SheetRenderOptions(1400, numOpts.Enabled, includeRemnants, true,
                        snap.prod.KerfAllowanceMm, snap.prod.MinimumRemnantDimensionMm);
                    foreach (int si in sheetIndices)
                    {
                        string filePath = Path.Combine(outputDir, $"{prefix}_S{si + 1}.{format}");
                        EnsureSafeOutputPath(filePath, snap.partsSnap, overwrite);
                        if (format == "svg")
                        {
                            var svgOut = SheetSvgRenderer.Render(snap.layoutSnap!, si, snap.partsSnap, renderOpts);
                            File.WriteAllText(filePath, svgOut.Svg, new System.Text.UTF8Encoding(false));
                        }
                        else
                        {
                            byte[]? pngBytes = host.RenderSheetPng(snap.layoutSnap!, si, snap.partsSnap, renderOpts, out _, out _);
                            if (pngBytes == null)
                                throw new NestingIpcException("PNG-рендерер недоступен в этом хосте; используйте format='svg'.");
                            File.WriteAllBytes(filePath, pngBytes);
                        }
                        RecordFile(filePath, si);
                    }
                    break;
                }
            }

            return (object)new
            {
                ok = true,
                format,
                outputDir,
                files = exported
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object?> ExecuteEstimateFolderQuoteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        var (baseOpts, prod, cost, numOpts) = await host.RunOnHostThreadAsync(() =>
        {
            RequireLicense();
            return (host.GetSessionOptions(), host.GetProductionSettings(), host.GetCostCalculatorSettings(), host.GetPartNumberingOptions());
        }).ConfigureAwait(false);

        string rawFolder = Text(arguments, "folderPath")
            ?? throw new NestingIpcException("Не указана папка с DXF (folderPath).");
        string folderPath = Path.GetFullPath(rawFolder);
        if (!Directory.Exists(folderPath))
            throw new NestingIpcException("Папка не найдена: " + folderPath);

        double widthMm = NullableNumber(arguments, "sheetWidthMm") ?? baseOpts.SheetWidthMm;
        double heightMm = NullableNumber(arguments, "sheetHeightMm") ?? baseOpts.SheetHeightMm;
        double gapMm = NullableNumber(arguments, "gapMm") ?? baseOpts.GapMm;
        double marginMm = NullableNumber(arguments, "marginMm") ?? baseOpts.MarginMm;
        double reserveRightMm = NullableNumber(arguments, "reserveRightMm") ?? 0;
        int rotStep = Int(arguments, "rotationStepDeg") ?? 90;
        int budgetSeconds = Math.Clamp(Int(arguments, "budgetSeconds") ?? 15, 3, 180);
        bool recursive = Bool(arguments, "recursive");
        string? defaultMat = Text(arguments, "defaultMaterial");
        if (string.IsNullOrWhiteSpace(defaultMat)) defaultMat = baseOpts.DefaultMaterial;
        double? defaultThick = NullableNumber(arguments, "defaultThicknessMm");
        string? exportDirRaw = Text(arguments, "exportDir");
        bool overwrite = Bool(arguments, "overwrite");

        if (widthMm <= 0 || heightMm <= 0 || gapMm < 0 || marginMm < 0 || 2 * marginMm >= Math.Min(widthMm, heightMm))
            throw new NestingIpcException("Недопустимые размеры листа или отступы.");
        if (reserveRightMm < 0 || reserveRightMm >= widthMm - 2 * marginMm)
            throw new NestingIpcException("Полоса справа должна быть >= 0 и меньше полезной ширины листа.");
        if (rotStep is not (90 or 45 or 30 or 15 or 1))
            throw new NestingIpcException("Шаг угла должен быть одним из: 90, 45, 30, 15, 1.");

        var searchOpt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.EnumerateFiles(folderPath, "*.*", searchOpt)
            .Where(p => p.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase) ||
                        p.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Length == 0)
            throw new NestingIpcException("В папке не найдено файлов DXF/IPT.");

        var quoteWs = new LayoutWorkspace();
        var quoteOpts = baseOpts.Clone();
        quoteOpts.SheetWidthMm = widthMm;
        quoteOpts.SheetHeightMm = heightMm;
        quoteOpts.GapMm = gapMm;
        quoteOpts.MarginMm = marginMm;
        quoteOpts.ReserveRightMm = reserveRightMm;
        quoteOpts.RotationStepDegrees = rotStep;

        var importedParts = new List<PartDefinition>();
        var importedMaps = new List<Dictionary<string, LayerOperation>>();
        var importErrors = new List<string>();

        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string dxfPath = file;
                string? iptMat = null;
                double? iptThick = null;
                if (file.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase))
                {
                    var exp = await host.TryExportInventorIptAsync(file, cancellationToken).ConfigureAwait(false);
                    if (exp == null) throw new NestingIpcException("Не удалось экспортировать IPT.");
                    dxfPath = exp.DxfPath;
                    iptMat = exp.Material;
                    iptThick = exp.ThicknessMm;
                }

                var (part, map) = await Task.Run(() =>
                {
                    var inspection = DxfLayerMapping.Inspect(dxfPath, quoteOpts.SoftDxfImport);
                    var layerMap = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase);
                    foreach (var layer in inspection.Layers)
                    {
                        layerMap[layer.Name] = quoteOpts.MergeAllDxfLayersToCut
                            ? (layer.Suggested == LayerOperation.Engrave ? LayerOperation.Engrave :
                               layer.Suggested == LayerOperation.Bend ? LayerOperation.Bend : LayerOperation.Cut)
                            : (layer.Suggested == LayerOperation.Unassigned ? LayerOperation.Cut : layer.Suggested);
                    }
                    var built = DxfLayerMapping.BuildAuto(
                        inspection, 1, layerMap, quoteOpts.ContourStitchToleranceMm, out _, quoteOpts.SoftDxfImport);

                    int qty = built.Quantity;
                    string mat = !string.IsNullOrWhiteSpace(iptMat) ? iptMat : built.Material;
                    double thick = iptThick is > 0 ? iptThick.Value : built.ThicknessMm;
                    int bends = built.BendCount;

                    if (quoteOpts.AutoParseFileNames)
                    {
                        var parsed = FileNameMetadataParser.Parse(file, quoteOpts.FileNameTemplates);
                        if (parsed.Quantity is >= 1 and <= 10000) qty = parsed.Quantity.Value;
                        if (!string.IsNullOrWhiteSpace(parsed.Material) && string.IsNullOrWhiteSpace(iptMat))
                            mat = parsed.Material!;
                        if (parsed.ThicknessMm is > 0 && !(iptThick is > 0))
                            thick = parsed.ThicknessMm.Value;
                        if (parsed.BendCount is >= 0 and <= 1000)
                            bends = parsed.BendCount.Value;
                    }

                    if (!string.IsNullOrWhiteSpace(defaultMat) &&
                        (string.IsNullOrWhiteSpace(mat) || string.Equals(mat, "Не указан", StringComparison.OrdinalIgnoreCase)))
                        mat = defaultMat.Trim();
                    if (defaultThick is > 0 && thick <= 0)
                        thick = Math.Round(defaultThick.Value, 3);

                    built = built with
                    {
                        SourcePath = file,
                        Name = Path.GetFileNameWithoutExtension(file),
                        Quantity = qty,
                        Material = mat,
                        ThicknessMm = thick,
                        BendCount = bends
                    };
                    return (built, layerMap);
                }, cancellationToken).ConfigureAwait(false);

                importedParts.Add(part);
                importedMaps.Add(map);
            }
            catch (Exception ex)
            {
                importErrors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        if (importedParts.Count == 0)
            throw new NestingIpcException("Не удалось импортировать ни одной детали: " + string.Join("; ", importErrors));

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            quoteWs.Session.AppendParts(importedParts, importedMaps, quoteOpts.MergeIdenticalPartsOnImport, "quote-import");

            var nestingOpts = quoteOpts.ToNestingOptions();
            var settings = new IrregularNestingSettings(
                Trials: 5,
                RotationStepDegrees: rotStep,
                MaxCandidatesPerPlacement: 240,
                TimeLimitSeconds: budgetSeconds,
                ReserveRightMm: reserveRightMm,
                MinimumRemnantDimensionMm: quoteOpts.MinimumRemnantDimensionMm);

            var outcome = IrregularNestingOptimizer.OptimizeByMaterialAndThickness(
                quoteWs.Session.Parts, nestingOpts, settings, cancellationToken: cancellationToken);
            quoteWs.Session.AdoptLayout(outcome.Layout, "quote-optimize", "Расчёт КП");

            var evaluation = LayoutSnapshot.Evaluate(quoteWs.Session);
            var prodReport = ProductionAnalysis.BuildReport(quoteWs.Session.Parts, outcome.Layout, prod);
            var costReport = CostCalculator.Calculate(quoteWs.Session.Parts, outcome.Layout, cost, prod);

            var groups = outcome.Layout.Sheets
                .GroupBy(s => (Mat: string.IsNullOrWhiteSpace(s.Material) ? "Не указан" : s.Material, Thk: Math.Round(s.ThicknessMm, 3)))
                .Select(g =>
                {
                    var sheetIndices = g.Select(s => s.Index).ToHashSet();
                    var sheetRows = prodReport.Sheets.Where(sr => sheetIndices.Contains(sr.SheetIndex)).ToArray();
                    double matArea = sheetRows.Sum(sr => sr.MaterialAreaMm2);
                    double sheetArea = g.Count() * widthMm * heightMm;
                    return new
                    {
                        material = g.Key.Mat,
                        thicknessMm = g.Key.Thk,
                        sheets = g.Count(),
                        placements = g.Sum(s => s.Placements.Count),
                        utilizationPercent = sheetArea > 0 ? Math.Round(matArea / sheetArea * 100.0, 2) : 0,
                        remnantAreaMm2 = Math.Round(sheetRows.Sum(sr => sr.RemnantAreaMm2), 0)
                    };
                })
                .ToArray();

            var exportedFiles = new List<object>();
            if (!string.IsNullOrWhiteSpace(exportDirRaw))
            {
                string exportDir = Path.GetFullPath(exportDirRaw);
                Directory.CreateDirectory(exportDir);

                string cnestPath = Path.Combine(exportDir, "quote.cnest");
                EnsureSafeOutputPath(cnestPath, quoteWs.Session.Parts, overwrite);
                NestingProjectStore.Save(cnestPath, quoteWs.Session.Parts, quoteWs.Session.LayerMaps, outcome.Layout, allowDraft: true);
                exportedFiles.Add(new { path = cnestPath, kind = "cnest", sizeBytes = new FileInfo(cnestPath).Length });

                string prodXlsx = Path.Combine(exportDir, "quote_production.xlsx");
                EnsureSafeOutputPath(prodXlsx, quoteWs.Session.Parts, overwrite);
                ProductionReportExporter.ExportXlsx(prodXlsx, prodReport);
                exportedFiles.Add(new { path = prodXlsx, kind = "xlsx_production", sizeBytes = new FileInfo(prodXlsx).Length });

                string costXlsx = Path.Combine(exportDir, "quote_cost.xlsx");
                EnsureSafeOutputPath(costXlsx, quoteWs.Session.Parts, overwrite);
                CostEstimateExporter.ExportXlsx(costXlsx, costReport, cost.PriceList);
                exportedFiles.Add(new { path = costXlsx, kind = "xlsx_cost", sizeBytes = new FileInfo(costXlsx).Length });

                var renderOpts = new SheetRenderOptions(1400, numOpts.Enabled, true, true,
                    prod.KerfAllowanceMm, prod.MinimumRemnantDimensionMm);
                for (int si = 0; si < outcome.Layout.Sheets.Count; si++)
                {
                    byte[]? pngBytes = host.RenderSheetPng(outcome.Layout, si, quoteWs.Session.Parts, renderOpts, out _, out _);
                    if (pngBytes != null)
                    {
                        string pngPath = Path.Combine(exportDir, $"quote_S{si + 1}.png");
                        EnsureSafeOutputPath(pngPath, quoteWs.Session.Parts, overwrite);
                        File.WriteAllBytes(pngPath, pngBytes);
                        exportedFiles.Add(new { path = pngPath, kind = "png", sheetIndex = si, sizeBytes = new FileInfo(pngPath).Length });
                    }
                    else
                    {
                        string svgPath = Path.Combine(exportDir, $"quote_S{si + 1}.svg");
                        EnsureSafeOutputPath(svgPath, quoteWs.Session.Parts, overwrite);
                        var svgOut = SheetSvgRenderer.Render(outcome.Layout, si, quoteWs.Session.Parts, renderOpts);
                        File.WriteAllText(svgPath, svgOut.Svg, new System.Text.UTF8Encoding(false));
                        exportedFiles.Add(new { path = svgPath, kind = "svg", sheetIndex = si, sizeBytes = new FileInfo(svgPath).Length });
                    }
                }
            }

            return (object)new
            {
                ok = true,
                folderPath,
                importedParts = quoteWs.Session.Parts.Count,
                totalPieces = quoteWs.Session.ExpectedCount,
                groups,
                evaluation,
                production = prodReport,
                cost = costReport,
                exportedFiles,
                importErrors
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureSafeOutputPath(string fullPath, IReadOnlyList<PartDefinition> parts, bool overwrite)
    {
        foreach (var p in parts)
        {
            if (string.IsNullOrWhiteSpace(p.SourcePath) || p.SourcePath.StartsWith("embedded://", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                if (string.Equals(Path.GetFullPath(p.SourcePath), fullPath, StringComparison.OrdinalIgnoreCase))
                    throw new NestingIpcException("Запрещено перезаписывать исходный файл детали: " + fullPath);
            }
            catch (NestingIpcException) { throw; }
            catch { }
        }
        if (File.Exists(fullPath) && !overwrite)
            throw new NestingIpcException($"Файл уже существует: {fullPath}. Передайте overwrite=true для перезаписи.");
    }

    private static string SanitizePrefix(string raw)
    {
        string name = Path.GetFileName(raw.Trim());
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "nesting" : name;
    }

    private static int[]? OptionalIntArray(JsonElement? arguments, string name)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty(name, out var property) ||
            property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (property.ValueKind != JsonValueKind.Array)
            throw new NestingIpcException($"Поле {name} должно быть массивом.");
        var list = new List<int>();
        foreach (var item in property.EnumerateArray())
        {
            if (!item.TryGetInt32(out int idx))
                throw new NestingIpcException($"Элементы {name} должны быть целыми числами.");
            list.Add(idx);
        }
        return list.Count == 0 ? null : list.ToArray();
    }

    private async Task<object?> ExecuteImportPartsAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        var (opts, hostKind) = await host.RunOnHostThreadAsync(() =>
        {
            RequireLicense();
            EnsureDirectControlIfDesktop();
            EnsureNotBusy();
            return (host.GetSessionOptions(), host.HostKind);
        }).ConfigureAwait(false);

        string[] rawPaths = StringArray(arguments, "paths");
        if (rawPaths.Length == 0)
            throw new NestingIpcException("Укажите непустой массив путей (paths).");

        bool recursive = Bool(arguments, "recursive");
        bool mergeIdentical = NullableBool(arguments, "mergeIdentical") ?? opts.MergeIdenticalPartsOnImport;
        bool mergeAllLayers = NullableBool(arguments, "mergeAllLayersToCut") ?? opts.MergeAllDxfLayersToCut;
        bool parseNames = NullableBool(arguments, "parseFileNames") ?? opts.AutoParseFileNames;
        string? defaultMat = Text(arguments, "defaultMaterial");
        if (string.IsNullOrWhiteSpace(defaultMat)) defaultMat = opts.DefaultMaterial;
        double? defaultThick = NullableNumber(arguments, "defaultThicknessMm");

        var filesToImport = new List<string>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in rawPaths)
        {
            string full = Path.GetFullPath(raw);
            if (Directory.Exists(full))
            {
                var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (string f in Directory.EnumerateFiles(full, "*.*", opt)
                    .Where(p => p.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase) ||
                                p.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (seen.Add(f)) filesToImport.Add(f);
                }
            }
            else if (File.Exists(full))
            {
                if (seen.Add(full)) filesToImport.Add(full);
            }
            else
            {
                errors.Add($"Путь не найден: {full}");
            }
        }

        if (filesToImport.Count == 0)
            throw new NestingIpcException(errors.Count > 0 ? string.Join("; ", errors) : "Не найдено ни одного файла DXF/IPT.");

        var importedParts = new List<PartDefinition>();
        var importedMaps = new List<Dictionary<string, LayerOperation>>();

        foreach (string file in filesToImport)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string dxfPath = file;
                string? iptMat = null;
                double? iptThick = null;

                if (file.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase))
                {
                    var exported = await host.TryExportInventorIptAsync(file, cancellationToken).ConfigureAwait(false);
                    if (exported == null)
                        throw new NestingIpcException("Не удалось экспортировать развёртку из IPT: " + file);
                    dxfPath = exported.DxfPath;
                    iptMat = exported.Material;
                    iptThick = exported.ThicknessMm;
                }

                var (part, map) = await Task.Run(() =>
                {
                    var inspection = DxfLayerMapping.Inspect(dxfPath, opts.SoftDxfImport);
                    var layerMap = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase);
                    foreach (var layer in inspection.Layers)
                    {
                        layerMap[layer.Name] = mergeAllLayers
                            ? (layer.Suggested == LayerOperation.Engrave ? LayerOperation.Engrave :
                               layer.Suggested == LayerOperation.Bend ? LayerOperation.Bend :
                               LayerOperation.Cut)
                            : (layer.Suggested == LayerOperation.Unassigned ? LayerOperation.Cut : layer.Suggested);
                    }
                    var built = DxfLayerMapping.BuildAuto(
                        inspection, 1, layerMap, opts.ContourStitchToleranceMm, out _, opts.SoftDxfImport);

                    int qty = built.Quantity;
                    string mat = !string.IsNullOrWhiteSpace(iptMat) ? iptMat : built.Material;
                    double thick = iptThick is > 0 ? iptThick.Value : built.ThicknessMm;
                    int bends = built.BendCount;

                    if (parseNames)
                    {
                        var parsed = FileNameMetadataParser.Parse(file, opts.FileNameTemplates);
                        if (parsed.Quantity is >= 1 and <= 10000) qty = parsed.Quantity.Value;
                        if (!string.IsNullOrWhiteSpace(parsed.Material) && string.IsNullOrWhiteSpace(iptMat))
                            mat = parsed.Material!;
                        if (parsed.ThicknessMm is > 0 && !(iptThick is > 0))
                            thick = parsed.ThicknessMm.Value;
                        if (parsed.BendCount is >= 0 and <= 1000)
                            bends = parsed.BendCount.Value;
                    }

                    if (!string.IsNullOrWhiteSpace(defaultMat) &&
                        (string.IsNullOrWhiteSpace(mat) || string.Equals(mat, "Не указан", StringComparison.OrdinalIgnoreCase)))
                        mat = defaultMat.Trim();
                    if (defaultThick is > 0 && thick <= 0)
                        thick = Math.Round(defaultThick.Value, 3);

                    built = built with
                    {
                        SourcePath = file,
                        Name = Path.GetFileNameWithoutExtension(file),
                        Quantity = qty,
                        Material = mat,
                        ThicknessMm = thick,
                        BendCount = bends
                    };
                    return (built, layerMap);
                }, cancellationToken).ConfigureAwait(false);

                importedParts.Add(part);
                importedMaps.Add(map);
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        if (importedParts.Count == 0)
            throw new NestingIpcException("Не удалось импортировать ни одной детали: " + string.Join("; ", errors));

        return await host.RunOnHostThreadAsync(() =>
        {
            var (added, merged) = Workspace.Session.AppendParts(
                importedParts, importedMaps, mergeIdentical,
                $"Импорт через MCP ({hostKind}): +{addedCountLabel(importedParts.Count)}");
            host.OnSessionMutated(NestingOperations.ImportParts);
            return new
            {
                ok = true,
                added,
                merged,
                totalParts = Workspace.Session.Parts.Count,
                expectedCount = Workspace.Session.ExpectedCount,
                errors,
                revisionId = Workspace.Session.RevisionId
            };
        }).ConfigureAwait(false);

        static string addedCountLabel(int n) => $"{n} поз.";
    }

    private async Task<object?> ExecuteRunNestingAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        string mode = (Text(arguments, "mode") ?? "optimize").Trim().ToLowerInvariant();
        if (mode is not ("optimize" or "fast" or "kit_fill"))
            throw new NestingIpcException("Недопустимый режим раскроя. Ожидается optimize, fast или kit_fill.");

        int budgetSeconds = Math.Clamp(Int(arguments, "budgetSeconds") ?? 15, 3, 300);
        int targetSheets = Math.Clamp(Int(arguments, "targetSheets") ?? 1, 1, 100);
        int? maxKits = Int(arguments, "maxKits");
        bool? asProposal = NullableBool(arguments, "asProposal");
        string? note = Text(arguments, "note");

        var prep = await host.RunOnHostThreadAsync(() =>
        {
            RequireLicense();
            EnsureNotBusy();
            if (Workspace.Session.Parts.Count == 0)
                throw new NestingIpcException("Нет деталей для раскладки.");
            if (Workspace.Pending != null)
                throw new NestingIpcException("Сначала примените или отклоните текущее предложение ИИ.");

            bool willMutateDirectly = !(host.HostKind == "desktop" &&
                (asProposal == true || (asProposal == null && Workspace.Session.Layout != null && !host.AllowDirectControl)));
            if (willMutateDirectly)
                EnsureDirectControlIfDesktop();

            var opCt = host.BeginNestingOperation();
            var opts = host.GetSessionOptions();
            var partsSnapshot = Workspace.Session.Parts.ToArray();
            var layoutSnapshot = Workspace.Session.Layout;
            string rev = Workspace.Session.RevisionId;
            var baseKitMap = host.GetKitBaseQuantities();
            return (opCt, opts, partsSnapshot, layoutSnapshot, rev, baseKitMap);
        }).ConfigureAwait(false);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, prep.opCt);
        var ct = linkedCts.Token;

        try
        {
            var nestingOpts = prep.opts.ToNestingOptions();
            var irregularSettings = new IrregularNestingSettings(
                Trials: 5,
                RotationStepDegrees: prep.opts.RotationStepDegrees,
                MaxCandidatesPerPlacement: 240,
                TimeLimitSeconds: budgetSeconds,
                ReserveRightMm: prep.opts.ReserveRightMm,
                MinimumRemnantDimensionMm: prep.opts.MinimumRemnantDimensionMm);

            if (mode == "kit_fill")
            {
                var baseKitParts = prep.partsSnapshot.Select(p =>
                    prep.baseKitMap.TryGetValue(p, out int bq) && bq > 0 ? p with { Quantity = bq } : p).ToArray();
                var baseBySource = new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < baseKitParts.Length; i++)
                    baseBySource[baseKitParts[i]] = baseKitParts[i].Quantity;

                var outcome = await Task.Run(() =>
                    KitSheetFillOptimizer.FillSheets(
                        baseKitParts,
                        nestingOpts,
                        new KitSheetFillRequest(targetSheets, maxKits),
                        irregularSettings,
                        cancellationToken: ct), ct).ConfigureAwait(false);

                if (!outcome.Succeeded || outcome.Layout == null)
                {
                    return new
                    {
                        ok = false,
                        mode = "kit_fill",
                        error = outcome.SummaryMessage,
                        minSheetsForOneKit = outcome.MinSheetsForOneKit,
                        theoreticalUpperBoundKits = outcome.TheoreticalUpperBoundKits
                    };
                }

                return await host.RunOnHostThreadAsync(() =>
                {
                    var scaledBaseMap = new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance);
                    for (int i = 0; i < outcome.ScaledParts.Count && i < baseKitParts.Length; i++)
                        scaledBaseMap[outcome.ScaledParts[i]] = baseKitParts[i].Quantity;

                    bool shouldPropose = host.HostKind == "desktop" &&
                        (asProposal == true || (asProposal == null && Workspace.Session.Layout != null && !host.AllowDirectControl));

                    if (shouldPropose)
                    {
                        Apply(Workspace.ProposePartsAndLayout(
                            outcome.ScaledParts,
                            outcome.Layout,
                            prep.rev,
                            note ?? $"На листы: {outcome.KitsPlaced} компл. на {outcome.TargetSheets} л.",
                            onApplied: () =>
                            {
                                host.RecordKitFill(scaledBaseMap, outcome.KitsPlaced, maxKits);
                                host.OnSessionMutated(NestingOperations.RunNesting);
                            }));
                        return (object)new
                        {
                            ok = true,
                            mode = "kit_fill",
                            status = "pending-operator-confirmation",
                            message = "Предложение показано оператору в окне Consysto Nesting.",
                            kitsPlaced = outcome.KitsPlaced,
                            targetSheets = outcome.TargetSheets,
                            proposal = Workspace.Pending == null ? null : LayoutSnapshot.Proposal(Workspace.Pending),
                            revisionId = Workspace.Session.RevisionId
                        };
                    }

                    if (!LayoutSafety.ValidateAll(outcome.Layout, out string kitErr))
                        throw new NestingIpcException("Раскладка комплектов не прошла проверку безопасности: " + kitErr);

                    host.RecordKitFill(scaledBaseMap, outcome.KitsPlaced, maxKits);
                    Workspace.Session.AdoptPartsAndLayout(
                        outcome.ScaledParts,
                        outcome.Layout,
                        "kit-fill",
                        $"MCP На листы: {outcome.KitsPlaced} компл. на {outcome.TargetSheets} л.");
                    host.OnSessionMutated(NestingOperations.RunNesting);
                    return (object)new
                    {
                        ok = true,
                        mode = "kit_fill",
                        applied = true,
                        kitsPlaced = outcome.KitsPlaced,
                        targetSheets = outcome.TargetSheets,
                        revisionId = Workspace.Session.RevisionId,
                        evaluation = LayoutSnapshot.Evaluate(Workspace.Session)
                    };
                }).ConfigureAwait(false);
            }

            NestingResult computedLayout;
            if (mode == "fast")
            {
                computedLayout = await Task.Run(() =>
                    ShelfNesting.PlaceByMaterialAndThickness(prep.partsSnapshot, nestingOpts), ct).ConfigureAwait(false);
            }
            else
            {
                var incumbent = IsCompatibleIncumbent(prep.layoutSnapshot, prep.partsSnapshot, nestingOpts)
                    ? prep.layoutSnapshot
                    : null;
                if (incumbent != null && irregularSettings.ReserveRightMm <= 0)
                {
                    computedLayout = await Task.Run(() =>
                        IrregularNestingOptimizer.ImproveExistingLayout(
                            incumbent,
                            TimeSpan.FromSeconds(irregularSettings.TimeLimitSeconds),
                            rotationStepDegrees: irregularSettings.RotationStepDegrees,
                            cancellationToken: ct,
                            minimumRemnantDimensionMm: irregularSettings.MinimumRemnantDimensionMm), ct).ConfigureAwait(false);
                }
                else
                {
                    var outcome = await Task.Run(() =>
                        IrregularNestingOptimizer.OptimizeByMaterialAndThickness(
                            prep.partsSnapshot,
                            nestingOpts,
                            irregularSettings,
                            seedLayout: incumbent,
                            cancellationToken: ct), ct).ConfigureAwait(false);
                    computedLayout = outcome.Layout;
                }
            }

            return await host.RunOnHostThreadAsync(() =>
            {
                bool shouldPropose = host.HostKind == "desktop" &&
                    (asProposal == true || (asProposal == null && Workspace.Session.Layout != null && !host.AllowDirectControl));

                if (shouldPropose)
                {
                    Apply(Workspace.ProposeLayout(computedLayout, prep.rev, note ?? $"Автораскрой ({mode})"));
                    return (object)new
                    {
                        ok = true,
                        mode,
                        status = "pending-operator-confirmation",
                        message = "Предложение показано оператору в окне Consysto Nesting.",
                        proposal = Workspace.Pending == null ? null : LayoutSnapshot.Proposal(Workspace.Pending),
                        revisionId = Workspace.Session.RevisionId
                    };
                }

                Workspace.Session.AdoptLayout(
                    computedLayout,
                    mode == "fast" ? "shelf" : "optimize",
                    $"MCP автораскрой ({mode}): листов {computedLayout.Sheets.Count}");
                host.OnSessionMutated(NestingOperations.RunNesting);
                return (object)new
                {
                    ok = true,
                    mode,
                    applied = true,
                    revisionId = Workspace.Session.RevisionId,
                    evaluation = LayoutSnapshot.Evaluate(Workspace.Session)
                };
            }).ConfigureAwait(false);
        }
        finally
        {
            host.EndNestingOperation();
        }
    }

    private static bool IsCompatibleIncumbent(NestingResult? layout, IReadOnlyList<PartDefinition> parts, NestingOptions opts)
    {
        if (layout == null) return false;
        if (Math.Abs(layout.Options.SheetWidthMm - opts.SheetWidthMm) > 0.01 ||
            Math.Abs(layout.Options.SheetHeightMm - opts.SheetHeightMm) > 0.01 ||
            Math.Abs(layout.Options.GapMm - opts.GapMm) > 0.01 ||
            Math.Abs(layout.Options.MarginMm - opts.MarginMm) > 0.01)
            return false;
        return layout.TotalCount == parts.Sum(p => p.Quantity) && LayoutSafety.ValidateAll(layout, out _);
    }

    private void RequireLicense()
    {
        var err = host.LicenseError();
        if (!string.IsNullOrEmpty(err))
            throw new NestingIpcException(err);
    }

    private void EnsureNotBusy()
    {
        if (host.IsBusy)
            throw new NestingIpcException("Выполняется расчёт раскладки. Дождитесь завершения или вызовите cancel_nesting.");
    }

    private void EnsureDirectControlIfDesktop()
    {
        if (host.HostKind == "desktop" && !host.AllowDirectControl)
            throw new NestingIpcException(
                "Прямое управление открытой раскладкой отключено. Используйте experiment_* + propose_experiment или включите прямое управление в Настройках → MCP.");
    }

    private LayoutExperiment Required(JsonElement? arguments)
    {
        var id = GuidArgument(arguments, "experimentId");
        return Workspace.Find(id) ?? throw new NestingIpcException(
            "Эксперимент не найден или устарел. Создайте новый.");
    }

    private LayoutExperiment RequiredMutable(JsonElement? arguments)
    {
        var experiment = Required(arguments);
        if (experiment.IsFrozen)
            throw new NestingIpcException("Эксперимент заморожен после отправки предложения оператору.");
        return experiment;
    }

    private static void Apply(LayoutCommandResult result)
    {
        if (!result.Ok) throw new NestingIpcException(result.Reason);
    }

    private static string? Text(JsonElement? arguments, string name)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object) return null;
        if (!value.TryGetProperty(name, out var property) ||
            property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    private static int? Int(JsonElement? arguments, string name)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object) return null;
        if (!value.TryGetProperty(name, out var property) ||
            property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return property.TryGetInt32(out int number) ? number : null;
    }

    private static double Number(JsonElement? arguments, string name, double fallback)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object) return fallback;
        if (!value.TryGetProperty(name, out var property) ||
            property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return fallback;
        return property.TryGetDouble(out double number) && double.IsFinite(number)
            ? number : fallback;
    }

    private static double? NullableNumber(JsonElement? arguments, string name)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object) return null;
        if (!value.TryGetProperty(name, out var property) ||
            property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return property.TryGetDouble(out double number) && double.IsFinite(number)
            ? number : null;
    }

    private static bool Bool(JsonElement? arguments, string name)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object) return false;
        return value.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.True;
    }

    private static bool? NullableBool(JsonElement? arguments, string name)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object) return null;
        if (!value.TryGetProperty(name, out var property) ||
            property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static string[] StringArray(JsonElement? arguments, string name)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var list = new List<string>();
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                list.Add(item.GetString()!);
        }
        return list.ToArray();
    }

    private static int[] IntArray(JsonElement? arguments, string name)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.Array)
            throw new NestingIpcException($"Не указан массив {name}.");
        var list = new List<int>();
        foreach (var item in property.EnumerateArray())
        {
            if (!item.TryGetInt32(out int idx))
                throw new NestingIpcException($"Элементы {name} должны быть целыми числами.");
            list.Add(idx);
        }
        if (list.Count == 0)
            throw new NestingIpcException($"Массив {name} не может быть пустым.");
        return list.ToArray();
    }

    private static List<ExperimentPlacementUpdate> BatchUpdates(JsonElement? arguments)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("placements", out var property) ||
            property.ValueKind != JsonValueKind.Array)
            throw new NestingIpcException("Не указан массив placements.");
        var list = new List<ExperimentPlacementUpdate>();
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new NestingIpcException("Каждый элемент placements должен быть объектом.");
            var id = GuidArgument(item, "placementId");
            double x = Number(item, "x", double.NaN);
            double y = Number(item, "y", double.NaN);
            double angle = Number(item, "angle", 0);
            bool mirrored = Bool(item, "mirrored");
            int? sheetIndex = Int(item, "sheetIndex");
            list.Add(new ExperimentPlacementUpdate(id, x, y, angle, mirrored, sheetIndex));
        }
        if (list.Count == 0)
            throw new NestingIpcException("Список placements не может быть пустым.");
        return list;
    }

    private static Guid GuidArgument(JsonElement? arguments, string name)
    {
        var text = Text(arguments, name) ?? throw new NestingIpcException(
            "Не указан идентификатор " + name + ".");
        return ParseGuid(text, name);
    }

    private static Guid[] Ids(JsonElement? arguments)
    {
        if (arguments is not { } value || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("placementIds", out var property) ||
            property.ValueKind != JsonValueKind.Array)
            throw new NestingIpcException("Не указаны идентификаторы размещений.");
        var ids = new List<Guid>();
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new NestingIpcException(
                    "Идентификатор размещения должен быть строкой.");
            ids.Add(ParseGuid(item.GetString() ?? "", "placementIds"));
        }
        if (ids.Count == 0)
            throw new NestingIpcException("Не указаны идентификаторы размещений.");
        return ids.ToArray();
    }

    private static Guid ParseGuid(string text, string name) =>
        Guid.TryParse(text, out var id) && id != Guid.Empty ? id :
            throw new NestingIpcException(
                $"Некорректный идентификатор в поле {name}: {text}");
}
