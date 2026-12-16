using System.Reflection;
using System.Text.Json;
using Consysto.Nesting.Core;
using Consysto.Nesting.Ipc;
using Consysto.Nesting.Rendering;

namespace Consysto.Nesting.Mcp;

public sealed class HybridNestingTransport
{
    private readonly NestingIpcClient desktopClient;
    private readonly object gate = new();
    private NestingRouter? headlessRouter;
    private string configuredMode;

    public HybridNestingTransport(NestingIpcClient desktopClient, string initialMode = "auto")
    {
        this.desktopClient = desktopClient ?? throw new ArgumentNullException(nameof(desktopClient));
        configuredMode = NormalizeMode(initialMode);
    }

    public string PipeName => desktopClient.PipeName;

    public string ConfiguredMode
    {
        get { lock (gate) return configuredMode; }
    }

    public string SetMode(string mode)
    {
        string normalized = NormalizeMode(mode);
        lock (gate) configuredMode = normalized;
        return normalized;
    }

    public async Task<string> CallRawAsync(string operation, object? arguments = null,
        CancellationToken cancellationToken = default)
    {
        string mode = ConfiguredMode;
        bool useDesktop = mode switch
        {
            "desktop" => true,
            "headless" => false,
            _ => desktopClient.IsAvailable()
        };

        if (useDesktop)
            return await desktopClient.CallRawAsync(operation, arguments, cancellationToken).ConfigureAwait(false);

        var router = GetOrCreateHeadlessRouter();
        JsonElement? argsElement = arguments == null
            ? null
            : JsonSerializer.SerializeToElement(arguments, NestingProtocol.Json);
        object? result = await router.ExecuteAsync(operation, argsElement, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(result, NestingProtocol.Json);
    }

    public async Task<string> GetStatusJsonAsync(CancellationToken cancellationToken = default)
    {
        string mode = ConfiguredMode;
        bool desktopUp = desktopClient.IsAvailable();
        bool useDesktop = mode == "desktop" || (mode == "auto" && desktopUp);

        string innerJson = await CallRawAsync(NestingOperations.Status, null, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(innerJson);
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in doc.RootElement.EnumerateObject())
                map[prop.Name] = prop.Value.Clone();
        }
        map["ok"] = JsonSerializer.SerializeToElement(true, NestingProtocol.Json);
        map["configuredMode"] = JsonSerializer.SerializeToElement(mode, NestingProtocol.Json);
        map["activeTarget"] = JsonSerializer.SerializeToElement(useDesktop ? "desktop" : "headless", NestingProtocol.Json);
        map["desktopAvailable"] = JsonSerializer.SerializeToElement(desktopUp, NestingProtocol.Json);
        map["pipe"] = JsonSerializer.SerializeToElement(desktopClient.PipeName, NestingProtocol.Json);
        return JsonSerializer.Serialize(map, NestingProtocol.Json);
    }

    private NestingRouter GetOrCreateHeadlessRouter()
    {
        lock (gate)
        {
            if (headlessRouter != null) return headlessRouter;
            var userSettings = NestingUserSettingsLoader.Load();
            var workspace = new LayoutWorkspace();
            var bridge = new HeadlessHostBridge(
                workspace,
                userSettings.SessionOptions,
                McpLicenseGate.LicenseError,
                () => McpLicenseGate.StatusName,
                allowDirectControl: true,
                productionSettings: userSettings.Production,
                costSettings: userSettings.Cost,
                pngRenderer: (layout, sheetIndex, parts, opts) =>
                {
                    var png = SheetPngRenderer.RenderPng(layout, sheetIndex, parts, opts);
                    return (png.PngBytes, png.WidthPx, png.HeightPx);
                });
            string ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.5.11";
            headlessRouter = new NestingRouter(workspace, bridge, "Consysto Nesting MCP", ver);
            return headlessRouter;
        }
    }

    private static string NormalizeMode(string mode)
    {
        string m = (mode ?? "").Trim().ToLowerInvariant();
        return m is "auto" or "desktop" or "headless"
            ? m
            : throw new NestingIpcException($"Недопустимый режим '{mode}'. Ожидается: auto, desktop или headless.");
    }
}
