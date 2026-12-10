using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Consysto.Nesting.InventorBridge;

internal static class Program
{
    private const string ProgId = "Inventor.Application";
    private const string FlatPatternFormat = "FLAT PATTERN DXF?AcadVersion=R12";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0].Equals("--probe", StringComparison.OrdinalIgnoreCase))
        {
            bool registered = Type.GetTypeFromProgID(ProgId, throwOnError: false) is not null;
            Console.WriteLine(JsonSerializer.Serialize(new { vendor = "Autodesk Inventor", progId = ProgId, registered }));
            return registered ? 0 : 3;
        }
        if (args.Length != 3 || !args[0].Equals("--export", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Usage: Consysto.Nesting.InventorBridge.exe --probe | --export <input.ipt> <output.dxf>");
            return 2;
        }

        try
        {
            ExportFlatPattern(args[1], args[2]);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
            return 1;
        }
    }

    private static void ExportFlatPattern(string sourcePath, string outputPath)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (!File.Exists(sourcePath) || !Path.GetExtension(sourcePath).Equals(".ipt", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Для импорта требуется существующий файл Inventor IPT.", sourcePath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        if (File.Exists(outputPath)) throw new IOException("Выходной DXF уже существует; перезапись запрещена.");

        byte[] sourceHash = HashFile(sourcePath);
        string work = Path.Combine(Path.GetTempPath(), "ConsystoNesting-Inventor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        string workingIpt = Path.Combine(work, Path.GetFileName(sourcePath));
        File.Copy(sourcePath, workingIpt, overwrite: false);
        if (!sourceHash.SequenceEqual(HashFile(workingIpt)))
            throw new IOException("Контрольная сумма временной копии IPT не совпадает с исходной.");

        object? appObject = null;
        object? documentObject = null;
        bool ownsApplication = false;
        int? ownedPid = null;
        try
        {
            var existingPids = Process.GetProcessesByName("Inventor").Select(p => p.Id).ToHashSet();
            var appType = Type.GetTypeFromProgID(ProgId, throwOnError: true)!;
            appObject = Activator.CreateInstance(appType) ?? throw new InvalidOperationException("Не удалось запустить Inventor через COM.");
            dynamic app = appObject;
            var processWait = Stopwatch.StartNew();
            while (processWait.Elapsed < TimeSpan.FromSeconds(30))
            {
                var newProcesses = Process.GetProcessesByName("Inventor").Where(p => !existingPids.Contains(p.Id)).ToArray();
                if (newProcesses.Length == 1) { ownedPid = newProcesses[0].Id; break; }
                if (newProcesses.Length > 1) break;
                Thread.Sleep(250);
            }
            if (ownedPid is null)
                throw new InvalidOperationException("Не удалось однозначно определить новый процесс Inventor. Импорт остановлен, чтобы не затронуть пользовательскую сессию.");
            ownsApplication = true;

            app.Visible = false;
            app.SilentOperation = true;
            dynamic documents = app.Documents;
            documentObject = documents.Open(workingIpt, false);
            dynamic document = documentObject;
            dynamic component = document.ComponentDefinition;
            if (!Convert.ToBoolean(component.HasFlatPattern))
                component.Unfold();
            if (!Convert.ToBoolean(component.HasFlatPattern))
                throw new InvalidOperationException("Inventor не смог построить развёртку детали.");

            dynamic material = component.Material;
            string materialName = Convert.ToString(material.Name) ?? "Не указан";
            double thicknessCm = Convert.ToDouble(component.Thickness.Value);
            double thicknessMm = thicknessCm * 10d;
            if (!double.IsFinite(thicknessMm) || thicknessMm <= 0 || thicknessMm > 100)
                throw new InvalidDataException("Inventor вернул недопустимую толщину листа.");

            dynamic dataIo = component.DataIO;
            dataIo.WriteDataToFile(FlatPatternFormat, outputPath);
            if (!File.Exists(outputPath) || new FileInfo(outputPath).Length < 32)
                throw new IOException("Inventor не создал корректный DXF развёртки.");

            var metadata = new ExportMetadata(
                true, Path.GetFileName(sourcePath), materialName, thicknessMm,
                HashFile(sourcePath).SequenceEqual(sourceHash),
                DateTimeOffset.UtcNow);
            File.WriteAllText(outputPath + ".json", JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }));
            if (!metadata.SourceUnchanged) throw new IOException("Исходный IPT изменился во время извлечения.");
            Console.WriteLine(JsonSerializer.Serialize(metadata));
        }
        finally
        {
            if (documentObject is not null)
            {
                try { ((dynamic)documentObject).Close(true); } catch { }
                Release(documentObject);
            }
            if (appObject is not null)
            {
                if (ownsApplication)
                {
                    try { ((dynamic)appObject).Quit(); } catch { }
                    if (ownedPid is int pid)
                    {
                        try
                        {
                            var owned = Process.GetProcessById(pid);
                            if (!owned.WaitForExit(10000)) owned.Kill(entireProcessTree: true);
                        }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                    }
                }
                Release(appObject);
            }
            try { Directory.Delete(work, recursive: true); } catch { }
            if (!sourceHash.SequenceEqual(HashFile(sourcePath)))
                throw new IOException("Контрольная сумма исходного IPT изменилась после извлечения.");
        }
    }

    private static byte[] HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return SHA256.HashData(stream);
    }
    private static void Release(object value)
    {
        try { if (Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); } catch { }
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    private sealed record ExportMetadata(bool Ok, string SourceFile, string Material,
        double ThicknessMm, bool SourceUnchanged, DateTimeOffset ExportedAtUtc);
}
