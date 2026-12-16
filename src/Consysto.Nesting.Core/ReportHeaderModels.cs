using System.Text;
using System.Text.Json;

namespace Consysto.Nesting.Core;

public sealed record CompanyProfile(
    string Id,
    string Role,
    string Name,
    string InnKpp = "",
    string Address = "",
    string Phone = "",
    string Email = "",
    string ContactPerson = "",
    string BankDetails = "");

public sealed record ReportHeaderInfo(
    string DocumentTitle = "",
    string DocumentNumber = "",
    string DocumentDate = "",
    string OrderTitle = "",
    string Notes = "",
    string ContractorId = "",
    CompanyProfile? Contractor = null,
    string CustomerId = "",
    CompanyProfile? Customer = null);

public static class CompanyDirectoryStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Consysto", "Nesting", "companies.json");

    public static List<CompanyProfile> Load(string? path = null)
    {
        string target = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
        if (!File.Exists(target)) return new List<CompanyProfile>();
        try
        {
            string json = File.ReadAllText(target, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<CompanyProfile>>(json, JsonOpts);
            if (list == null) return new List<CompanyProfile>();
            return list
                .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Id) && !string.IsNullOrWhiteSpace(c.Name))
                .ToList();
        }
        catch
        {
            return new List<CompanyProfile>();
        }
    }

    public static void Save(IReadOnlyList<CompanyProfile> profiles, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        string target = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
        string? dir = Path.GetDirectoryName(Path.GetFullPath(target));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(profiles, JsonOpts);
        File.WriteAllText(target, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static CompanyProfile Upsert(CompanyProfile profile, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string id = string.IsNullOrWhiteSpace(profile.Id)
            ? Guid.NewGuid().ToString("N")[..12]
            : profile.Id.Trim();
        string role = profile.Role is "contractor" or "customer" or "both" ? profile.Role : "both";
        var normalized = profile with
        {
            Id = id,
            Role = role,
            Name = (profile.Name ?? "").Trim(),
            InnKpp = (profile.InnKpp ?? "").Trim(),
            Address = (profile.Address ?? "").Trim(),
            Phone = (profile.Phone ?? "").Trim(),
            Email = (profile.Email ?? "").Trim(),
            ContactPerson = (profile.ContactPerson ?? "").Trim(),
            BankDetails = (profile.BankDetails ?? "").Trim()
        };

        var list = Load(path);
        int idx = list.FindIndex(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) list[idx] = normalized;
        else list.Add(normalized);
        Save(list, path);
        return normalized;
    }

    public static bool Delete(string id, string? path = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var list = Load(path);
        int removed = list.RemoveAll(c => string.Equals(c.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        if (removed > 0) Save(list, path);
        return removed > 0;
    }

    public static string FormatRequisitesLine(CompanyProfile? c)
    {
        if (c == null || string.IsNullOrWhiteSpace(c.Name)) return "";
        var parts = new List<string> { c.Name.Trim() };
        if (!string.IsNullOrWhiteSpace(c.InnKpp)) parts.Add($"ИНН/КПП: {c.InnKpp.Trim()}");
        if (!string.IsNullOrWhiteSpace(c.Address)) parts.Add(c.Address.Trim());
        if (!string.IsNullOrWhiteSpace(c.Phone)) parts.Add($"тел.: {c.Phone.Trim()}");
        if (!string.IsNullOrWhiteSpace(c.Email)) parts.Add(c.Email.Trim());
        if (!string.IsNullOrWhiteSpace(c.ContactPerson)) parts.Add($"контакт: {c.ContactPerson.Trim()}");
        if (!string.IsNullOrWhiteSpace(c.BankDetails)) parts.Add(c.BankDetails.Trim());
        return string.Join(" · ", parts);
    }
}
