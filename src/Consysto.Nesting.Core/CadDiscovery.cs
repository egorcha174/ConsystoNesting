using Microsoft.Win32;

namespace Consysto.Nesting.Core;

public sealed record CadInstallation(string Vendor, string ProgId, bool Registered,
    IReadOnlyList<string> InstalledProducts, string Status)
{
    public bool AdapterReady => false; // No CAD adapter is marked ready before actual export test.
}

/// <summary>Read-only discovery. Never starts CAD, never probes COM by activation.</summary>
public static class CadDiscovery
{
    private static readonly (string vendor,string progId,string[] nameFragments)[] Catalog =
    {
        ("Autodesk Inventor","Inventor.Application",new[]{"Autodesk Inventor"}),
        ("SolidWorks","SldWorks.Application",new[]{"SOLIDWORKS"}),
        ("КОМПАС-3D","KOMPAS.Application.7",new[]{"КОМПАС-3D","KOMPAS-3D"})
    };

    public static IReadOnlyList<CadInstallation> Scan()
    {
        var products = InstalledProducts();
        return Catalog.Select(spec =>
        {
            bool registered = false;
            try { registered = OperatingSystem.IsWindows() &&
                Type.GetTypeFromProgID(spec.progId, false) != null; }
            catch { /* Report API unavailable, never activate. */ }
            var found = products.Where(name => spec.nameFragments.Any(fragment =>
                name.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
            var status = registered ? CoreLoc.T("COM API зарегистрирован; адаптер ещё не проверен", "COM API registered; adapter not yet verified") :
                found.Length>0 ? CoreLoc.T("CAD установлен; COM API не найден", "CAD installed; COM API not found") : CoreLoc.T("Не обнаружен", "Not detected");
            var vendor = spec.vendor == "КОМПАС-3D" ? CoreLoc.T("КОМПАС-3D", "KOMPAS-3D") : spec.vendor;
            return new CadInstallation(vendor,spec.progId,registered,found,status);
        }).ToArray();
    }
    private static IReadOnlyList<string> InstalledProducts()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<string>();
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,view);
                using var uninstall = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if(uninstall == null) continue;
                foreach (var keyName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var app = uninstall.OpenSubKey(keyName);
                        var name = app?.GetValue("DisplayName") as string;
                        var version = app?.GetValue("DisplayVersion") as string;
                        if (!string.IsNullOrWhiteSpace(name)) results.Add(name +
                            (string.IsNullOrWhiteSpace(version)? "": " ("+version+")"));
                    }
                    catch { /* One broken uninstall entry must not block discovery. */ }
                }
            }
            catch { /* Registry permission/bitness limitations. */ }
        }
        return results.ToArray();
    }
}
