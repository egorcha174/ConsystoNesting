using System.Reflection;
using Consysto.Licensing;

namespace Consysto.Nesting.Mcp;

internal static class McpLicenseGate
{
    private static readonly Lazy<LicenseValidator> Validator = new(() =>
        new LicenseValidator(Products.Nesting, LicenseCodec.LoadPublicKey(PublicKey.Pem), BuildDate()));

    private static DateTimeOffset BuildDate()
    {
        var raw = Assembly.GetExecutingAssembly()
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "BuildDate")?.Value;
        return DateTimeOffset.TryParse(raw, out var d) ? d : DateTimeOffset.UtcNow;
    }

    public static LicenseCheck Evaluate()
    {
        try
        {
            string? key = LicenseStore.Load(Products.Nesting);
            return Validator.Value.Check(key);
        }
        catch
        {
            return new LicenseCheck(LicenseStatus.Missing, null);
        }
    }

    public static string? LicenseError()
    {
        var check = Evaluate();
        if (check.IsPaid) return null;
        return check.Status switch
        {
            LicenseStatus.TrialEnded => "Пробный период Consysto Nesting завершён.",
            LicenseStatus.Expired => "Срок действия лицензии Consysto Nesting истёк.",
            LicenseStatus.UpdatesExpired => "Версия вышла после окончания срока обновлений по ключу.",
            LicenseStatus.WrongMachine => "Лицензия Consysto Nesting привязана к другому компьютеру.",
            LicenseStatus.WrongProduct => "Этот ключ выдан для другого продукта Consysto.",
            LicenseStatus.NeedsActivation => "Ключ лицензии не активирован. Активируйте его в окне Consysto Nesting.",
            LicenseStatus.Invalid => "Файл лицензии Consysto Nesting повреждён.",
            _ => "Требуется действующая лицензия или пробный период Consysto Nesting."
        };
    }

    public static string StatusName => Evaluate().Status.ToString();
}
