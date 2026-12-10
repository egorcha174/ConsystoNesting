using System.Diagnostics;
using System.Text.Json;

namespace Consysto.Nesting.Desktop;

internal static class InventorImportService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static async Task<InventorImportResult> ExportFlatPatternAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        string bridge = Path.Combine(AppContext.BaseDirectory, "inventor-bridge", "Consysto.Nesting.InventorBridge.exe");
        if (!File.Exists(bridge))
            throw new FileNotFoundException(AppLoc.T("Не найден модуль импорта Inventor. Переустановите или пересоберите Consysto Nesting.", "Inventor import bridge not found. Reinstall or rebuild Consysto Nesting."), bridge);

        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Consysto", "Nesting", "InventorImports");
        Directory.CreateDirectory(root);
        string folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string dxf = Path.Combine(folder, Path.GetFileNameWithoutExtension(sourcePath) + ".dxf");

        var start = new ProcessStartInfo(bridge)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = folder
        };
        start.ArgumentList.Add("--export");
        start.ArgumentList.Add(Path.GetFullPath(sourcePath));
        start.ArgumentList.Add(dxf);

        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException(AppLoc.T("Не удалось запустить модуль импорта Inventor.", "Failed to start Inventor import bridge."));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            if (process.ExitCode != 0)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? AppLoc.T($"Inventor завершил экспорт с кодом {process.ExitCode}.", $"Inventor export exited with code {process.ExitCode}.") : stderr.Trim());
            if (!File.Exists(dxf) || !File.Exists(dxf + ".json"))
                throw new IOException(AppLoc.T("Модуль Inventor не создал DXF и файл метаданных.", "Inventor bridge did not produce DXF and metadata files."));

            var metadata = JsonSerializer.Deserialize<BridgeMetadata>(await File.ReadAllTextAsync(dxf + ".json", cancellationToken), JsonOptions)
                ?? throw new InvalidDataException(AppLoc.T("Не удалось прочитать метаданные развёртки Inventor.", "Failed to read Inventor flat-pattern metadata."));
            if (!metadata.Ok || !metadata.SourceUnchanged || metadata.ThicknessMm <= 0)
                throw new InvalidDataException(AppLoc.T("Проверка результата экспорта Inventor не пройдена.", "Inventor export verification failed."));
            return new InventorImportResult(dxf, metadata.Material, metadata.ThicknessMm);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { Directory.Delete(folder, recursive: true); } catch { }
            throw;
        }
    }

    private sealed record BridgeMetadata(bool Ok, string SourceFile, string Material, double ThicknessMm,
        bool SourceUnchanged, DateTimeOffset ExportedAtUtc);
}

internal sealed record InventorImportResult(string DxfPath, string Material, double ThicknessMm);
